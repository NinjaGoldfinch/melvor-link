//! The listeners: what happens before the upgrade, one task for each WebSocket, the route for Discord, the
//! route for the card, and the program's loops. Anyone on the internet can get to the first listener, so nothing
//! without the token changes anything. The card's listener is on loopback and has that one route.

use crate::card;
use crate::discord::{self, MAX_BODY};
use crate::event::{HubEvent, loggable_kind};
use crate::hub::{Hub, send_loop};
use crate::log::{Log, LogLimit};
use crate::players::{Connection, PlayerId, Players, Roster};
use crate::queue::Queue;
use crate::settings::{Discord, PlayerToken};
use crate::state::Alert;
use crate::{Message, Token, VERSION};
use axum::Router;
use axum::body::Bytes;
use axum::extract::rejection::BytesRejection;
use axum::extract::ws::rejection::WebSocketUpgradeRejection;
use axum::extract::ws::{CloseFrame, Message as Frame, WebSocket, WebSocketUpgrade};
use axum::extract::{DefaultBodyLimit, State as Shares};
use axum::http::{HeaderMap, HeaderValue, Method, StatusCode, header};
use axum::response::{IntoResponse, Response};
use axum::routing::{any, get, post};
use hyper_util::rt::TokioIo;
use hyper_util::service::TowerToHyperService;
use std::convert::Infallible;
use std::future::Future;
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpListener;
use tokio::sync::{Notify, OwnedSemaphorePermit, Semaphore, watch};
use tokio::task::JoinHandle;
use tokio::time::{Instant, sleep, sleep_until, timeout, timeout_at};

/// Connections that have not yet sent a good `hello`.
pub const PLACES: usize = 16;
/// Connections in the HTTP part. More wait in the system's queue.
pub const HTTP_PLACES: usize = 64;
/// Connections of one player that are alive after a good `hello`: the current one and those still being
/// closed.
pub const PLAYER_PLACES: usize = 4;
/// Connections to the card's listener, apart from [`HTTP_PLACES`]. More wait in the system's queue.
pub const CARD_PLACES: usize = 4;
pub const MAX_MESSAGE: usize = 64 * 1024;
pub const MAX_HELLO: usize = 4 * 1024;

/// For the whole HTTP part, and again for the `hello`.
const FIRST_LIMIT: Duration = Duration::from_secs(10);
const SEND_LIMIT: Duration = Duration::from_secs(10);
const CLOSE_LIMIT: Duration = Duration::from_secs(5);
const PING_EVERY: Duration = Duration::from_secs(20);
const SILENCE: Duration = Duration::from_secs(60);
const STOP_LIMIT: Duration = Duration::from_secs(5);

const NORMAL: u16 = 1000;
const GOING_AWAY: u16 = 1001;
const PROTOCOL_ERROR: u16 = 1002;
const POLICY: u16 = 1008;
const TRY_AGAIN_LATER: u16 = 1013;

pub(crate) struct Inner {
    players: Players,
    pub(crate) queue: Queue,
    refused_token: LogLimit,
    ignored: LogLimit,
}

/// What every task shares. The lock is never held across an `await`.
pub(crate) struct Shared {
    roster: Roster,
    /// None when `/discord` is off.
    discord: Option<Discord>,
    /// The card's token. None when the card is off.
    card: Option<Token>,
    inner: Mutex<Inner>,
    pub(crate) wake: Notify,
    pub(crate) log: Log,
    start: Instant,
    stopping: watch::Sender<bool>,
    /// One for each player, in the roster's order.
    seats: Vec<Seat>,
    /// Each mod's connection holds a receiver until it has ended.
    mods: watch::Sender<()>,
    places: Arc<Semaphore>,
    http: Arc<Semaphore>,
    card_places: Arc<Semaphore>,
}

/// What the connections of one player share.
struct Seat {
    /// The number of the current connection.
    current: watch::Sender<u64>,
    open: Arc<Semaphore>,
}

impl Shared {
    pub(crate) fn lock(&self) -> MutexGuard<'_, Inner> {
        // Poisoned only by a panic, after which nothing here can be trusted.
        self.inner.lock().unwrap_or_else(|_| {
            self.log.line("The bridge's memory is broken. Stopping.");
            std::process::exit(1)
        })
    }

    pub(crate) fn now(&self) -> Duration {
        self.start.elapsed()
    }

    pub(crate) fn is_stopping(&self) -> bool {
        *self.stopping.borrow()
    }

    /// Queues events for the hub.
    fn pass_on(&self, inner: &mut Inner, events: impl IntoIterator<Item = HubEvent>) {
        for event in events {
            self.log.line(&format!("Passed on {}.", event.summary()));
            self.enqueue(inner, event);
        }
    }

    /// Queues the renewal of an open alert.
    fn renew(&self, inner: &mut Inner, event: HubEvent) {
        let kind = loggable_kind(&event.kind);
        self.log.line(&format!("Renewed {kind}."));
        self.enqueue(inner, event);
    }

    fn enqueue(&self, inner: &mut Inner, event: HubEvent) {
        if let Some(line) = inner.queue.push(event) {
            self.log.line(line);
        }
        self.wake.notify_one();
    }

    fn ignore(&self, inner: &mut Inner, line: &str) {
        if inner.ignored.allow(line, self.now()) {
            self.log.line(line);
        }
    }
}

/// The bridge without its listener, so that tests can give it streams of their own.
#[derive(Clone)]
pub struct Bridge {
    shared: Arc<Shared>,
}

/// A player's newest snapshot.
#[derive(Debug)]
pub struct Snapshot {
    pub data: serde_json::Value,
    pub arrived_ago: Duration,
    /// How long ago the last fresh one came. None when the snapshot is null.
    pub fresh_ago: Option<Duration>,
}

/// The tasks that run beside the connections. Neither ends by itself before the bridge stops.
pub struct Tasks {
    pub sender: JoinHandle<()>,
    pub ticker: JoinHandle<()>,
}

impl Bridge {
    /// `started` is the wall-clock time of the start, since 1970.
    /// `token` is the owner's.
    pub fn new(
        token: Token,
        players: Vec<PlayerToken>,
        discord: Option<Discord>,
        card: Option<Token>,
        gone_after: Duration,
        started: Duration,
        log: Log,
    ) -> Bridge {
        let minute = Duration::from_secs(60);
        let roster = Roster::new(token, players);
        let seats = roster
            .ids()
            .map(|_| Seat {
                current: watch::Sender::new(0),
                open: Arc::new(Semaphore::new(PLAYER_PLACES)),
            })
            .collect();
        Bridge {
            shared: Arc::new(Shared {
                inner: Mutex::new(Inner {
                    players: Players::new(&roster, gone_after, started),
                    queue: Queue::default(),
                    refused_token: LogLimit::new(minute),
                    ignored: LogLimit::new(minute),
                }),
                wake: Notify::new(),
                log,
                start: Instant::now(),
                stopping: watch::Sender::new(false),
                roster,
                discord,
                card,
                seats,
                mods: watch::Sender::new(()),
                places: Arc::new(Semaphore::new(PLACES)),
                http: Arc::new(Semaphore::new(HTTP_PLACES)),
                card_places: Arc::new(Semaphore::new(CARD_PLACES)),
            }),
        }
    }

    /// Starts the sender and the one-second tick.
    pub fn start(&self, hub: impl Hub) -> Tasks {
        let sender = tokio::spawn(send_loop(self.shared.clone(), hub));
        let shared = self.shared.clone();
        let ticker = tokio::spawn(async move {
            loop {
                sleep(Duration::from_secs(1)).await;
                let now = shared.now();
                let mut inner = shared.lock();
                let events = inner.players.tick(now);
                shared.pass_on(&mut inner, events);
                // After the tick, so what it has just resolved is not renewed.
                if let Some(event) = inner.players.renewal(now) {
                    shared.renew(&mut inner, event);
                }
            }
        });
        Tasks { sender, ticker }
    }

    /// The newest snapshot of the player with this name. None for an unknown name, or before the first one.
    pub fn snapshot(&self, name: &str) -> Option<Snapshot> {
        let player = self.shared.roster.by_name(name)?;
        let now = self.shared.now();
        let kept = self.shared.lock().players.snapshot(player)?;
        Some(Snapshot {
            data: kept.data,
            arrived_ago: now.saturating_sub(kept.arrived),
            fresh_ago: kept.fresh_at.map(|at| now.saturating_sub(at)),
        })
    }

    /// Waits for room in the HTTP part.
    pub async fn admit(&self) -> Option<OwnedSemaphorePermit> {
        // It fails only for a closed semaphore, and this one is never closed.
        self.shared.http.clone().acquire_owned().await.ok()
    }

    /// Serves one connection in a task of its own.
    pub fn serve<S>(&self, admitted: Option<OwnedSemaphorePermit>, stream: S)
    where
        S: AsyncRead + AsyncWrite + Unpin + Send + 'static,
    {
        let mut router = Router::new()
            .route("/", get(upgrade))
            .route("/healthz", get(healthz));
        if self.shared.discord.is_some() {
            let route = post(interaction).layer(DefaultBodyLimit::max(MAX_BODY));
            router = router.route("/discord", route);
        }
        serve_http(router.with_state(self.shared.clone()), admitted, stream);
    }

    /// Waits for room on the card's listener.
    pub async fn admit_card(&self) -> Option<OwnedSemaphorePermit> {
        // It fails only for a closed semaphore, and this one is never closed.
        self.shared.card_places.clone().acquire_owned().await.ok()
    }

    /// Serves one connection of the card's listener in a task of its own. Without the card's token there is
    /// no route at all.
    pub fn serve_card<S>(&self, admitted: Option<OwnedSemaphorePermit>, stream: S)
    where
        S: AsyncRead + AsyncWrite + Unpin + Send + 'static,
    {
        let mut router = Router::new();
        if self.shared.card.is_some() {
            // `any`, because axum's `get` also answers HEAD.
            router = router.route("/card", any(card_request));
        }
        serve_http(router.with_state(self.shared.clone()), admitted, stream);
    }

    /// Closes every mod's connection with 1001 and empties the queue, both within 5 seconds.
    pub async fn stop(&self, tasks: Tasks) {
        tasks.ticker.abort();
        self.shared.stopping.send_replace(true);
        self.shared.wake.notify_one();
        let done = async {
            self.shared.mods.closed().await;
            // A panic has already ended the program, and there is nothing to add here.
            let _ = tasks.sender.await;
        };
        if timeout(STOP_LIMIT, done).await.is_err() && !self.shared.lock().queue.is_empty() {
            self.shared
                .log
                .line("Stopping with something still waiting. It is lost.");
        }
    }

    /// The program: accepts until `stop` is done. `card` is the card's listener, which needs the card's
    /// token.
    pub async fn run(
        &self,
        listener: TcpListener,
        card: Option<TcpListener>,
        hub: impl Hub,
        stop: impl Future<Output = ()>,
    ) -> Result<(), &'static str> {
        if card.is_some() && self.shared.card.is_none() {
            return Err("there is a listener for the card and no token");
        }
        let mut tasks = self.start(hub);
        // The listeners live in this block, so both refuse new connections before the stop begins.
        {
            let mods = self.accept(listener);
            let cards = async {
                match card {
                    Some(card) => self.accept_card(card).await,
                    None => std::future::pending().await,
                }
            };
            tokio::pin!(stop, mods, cards);
            tokio::select! {
                _ = &mut stop => {}
                _ = &mut tasks.sender => return Err("the sender ended"),
                _ = &mut tasks.ticker => return Err("the tick ended"),
                never = &mut mods => match never {},
                never = &mut cards => match never {},
            }
        }
        self.stop(tasks).await;
        Ok(())
    }

    /// Accepts for ever. A fault pauses this loop only.
    async fn accept(&self, listener: TcpListener) -> Infallible {
        loop {
            let admitted = self.admit().await;
            match listener.accept().await {
                Ok((stream, _)) => self.serve(admitted, stream),
                Err(_) => {
                    drop(admitted);
                    self.shared.log.line("Could not accept a connection.");
                    sleep(Duration::from_secs(1)).await;
                }
            }
        }
    }

    /// As [`Bridge::accept`], for the card's listener and with its places.
    async fn accept_card(&self, listener: TcpListener) -> Infallible {
        loop {
            let admitted = self.admit_card().await;
            match listener.accept().await {
                Ok((stream, _)) => self.serve_card(admitted, stream),
                Err(_) => {
                    drop(admitted);
                    self.shared
                        .log
                        .line("Could not accept a connection for the card.");
                    sleep(Duration::from_secs(1)).await;
                }
            }
        }
    }
}

/// The HTTP part of one connection, in a task of its own, with the limits both listeners have.
fn serve_http<S>(router: Router, admitted: Option<OwnedSemaphorePermit>, stream: S)
where
    S: AsyncRead + AsyncWrite + Unpin + Send + 'static,
{
    tokio::spawn(async move {
        let connection = hyper::server::conn::http1::Builder::new()
            .max_buf_size(16384)
            .keep_alive(false)
            .serve_connection(TokioIo::new(stream), TowerToHyperService::new(router))
            .with_upgrades();
        // It ends at the upgrade, so this never cuts a WebSocket. How it ended is nobody's business.
        let _ = timeout(FIRST_LIMIT, connection).await;
        drop(admitted);
    });
}

/// The deploy reads the version from here, to tell the new program from the old one.
async fn healthz() -> impl IntoResponse {
    let body = format!(r#"{{"ok":true,"version":"{VERSION}"}}"#);
    ([(header::CONTENT_TYPE, "application/json")], body)
}

/// A request of Discord's (see [`discord`]). It takes none of the places for a `hello` and changes nothing.
async fn interaction(
    Shares(shared): Shares<Arc<Shared>>,
    headers: HeaderMap,
    body: Result<Bytes, BytesRejection>,
) -> Response {
    // The rejection's own answer is not used: it says more than it needs to.
    let body = match body {
        Ok(body) => body,
        Err(rejection) if rejection.status() == StatusCode::PAYLOAD_TOO_LARGE => {
            return StatusCode::PAYLOAD_TOO_LARGE.into_response();
        }
        Err(_) => return StatusCode::BAD_REQUEST.into_response(),
    };
    // The route is there only with the settings.
    let Some(settings) = &shared.discord else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let now = shared.now();
    let answer = {
        let mut inner = shared.lock();
        let answer = discord::answer(
            settings,
            &headers,
            &body,
            &shared.roster,
            &inner.players,
            now,
        );
        if let Some(line) = answer.line {
            shared.ignore(&mut inner, line);
        }
        answer
    };
    response(answer)
}

/// The program's on the same server (see [`card`]). Its body is never read.
async fn card_request(
    Shares(shared): Shares<Arc<Shared>>,
    method: Method,
    headers: HeaderMap,
) -> Response {
    // The route is there only with the token.
    let Some(token) = &shared.card else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let now = shared.now();
    let answer = {
        let mut inner = shared.lock();
        let answer = card::answer(
            token,
            &method,
            &headers,
            &shared.roster,
            &inner.players,
            now,
        );
        if let Some(line) = answer.line {
            shared.ignore(&mut inner, line);
        }
        answer
    };
    let mut response = response(answer);
    if response.status() == StatusCode::METHOD_NOT_ALLOWED {
        let allowed = HeaderValue::from_static("GET");
        response.headers_mut().insert(header::ALLOW, allowed);
    }
    response
}

/// An answer's status, with its body as JSON when it has one.
fn response(answer: discord::Answer) -> Response {
    match answer.body {
        Some(body) => {
            let json = [(header::CONTENT_TYPE, "application/json")];
            (answer.status, json, body).into_response()
        }
        None => answer.status.into_response(),
    }
}

async fn upgrade(
    Shares(shared): Shares<Arc<Shared>>,
    headers: HeaderMap,
    websocket: Result<WebSocketUpgrade, WebSocketUpgradeRejection>,
) -> Response {
    if headers.contains_key(header::ORIGIN) {
        return StatusCode::FORBIDDEN.into_response();
    }
    let websocket = match websocket {
        Ok(websocket) => websocket,
        Err(rejection) => return rejection.into_response(),
    };
    // Given back when dropped, on every path.
    let Ok(place) = shared.places.clone().try_acquire_owned() else {
        return StatusCode::SERVICE_UNAVAILABLE.into_response();
    };
    let hello_by = Instant::now() + FIRST_LIMIT;
    websocket
        .read_buffer_size(8 * 1024)
        .write_buffer_size(4 * 1024)
        // Without a limit every unread pong waits in memory.
        .max_write_buffer_size(64 * 1024)
        .max_message_size(MAX_MESSAGE)
        .max_frame_size(MAX_MESSAGE)
        .on_upgrade(move |socket| connection(shared, socket, place, hello_by))
}

/// How the wait for a `hello` ended.
enum First {
    Good(PlayerId),
    /// Close with this status.
    Close(u16),
    /// The other side closed or is gone.
    Ended,
}

async fn connection(
    shared: Arc<Shared>,
    mut socket: WebSocket,
    place: OwnedSemaphorePermit,
    hello_by: Instant,
) {
    let mut stopping = shared.stopping.subscribe();
    let first = loop {
        tokio::select! {
            _ = sleep_until(hello_by) => break First::Close(PROTOCOL_ERROR),
            _ = until(&mut stopping, |stop| *stop) => break First::Close(GOING_AWAY),
            frame = socket.recv() => match frame {
                Some(Ok(Frame::Ping(_) | Frame::Pong(_))) => {}
                Some(Ok(Frame::Text(text))) => break hello(&shared, text.as_str()),
                Some(Ok(Frame::Binary(_))) => break First::Close(PROTOCOL_ERROR),
                Some(Ok(Frame::Close(_))) => break First::Ended,
                // A message over 64 KB among them.
                Some(Err(_)) | None => return,
            },
        }
    };
    let player = match first {
        First::Good(player) => player,
        First::Close(status) => return close_and_drain(socket, Some(status)).await,
        First::Ended => return close_and_drain(socket, None).await,
    };
    let name = shared.roster.name(player);
    let seat = &shared.seats[player.index()];
    // Held until this task ends, the reading after a close included.
    let Ok(_open) = seat.open.clone().try_acquire_owned() else {
        let line = format!("{name}: Refused a connection, too many are open.");
        shared.ignore(&mut shared.lock(), &line);
        // `place` is kept until it has closed, as for a wrong token.
        return close_and_drain(socket, Some(TRY_AGAIN_LATER)).await;
    };
    drop(place);

    let _alive = shared.mods.subscribe();
    let mut current = seat.current.subscribe();
    let this = {
        let mut inner = shared.lock();
        let this = inner.players.hello(player, shared.now());
        seat.current.send_replace(this.number());
        this
    };
    shared.log.line(&format!("{name}: A mod connected."));

    let mut ping = tokio::time::interval_at(Instant::now() + PING_EVERY, PING_EVERY);
    let mut heard = Instant::now();
    let close = loop {
        // It waits for the socket, its timers and the signals only, never for the hub, so a ping is
        // answered at once.
        tokio::select! {
            _ = until(&mut stopping, |stop| *stop) => break Some(GOING_AWAY),
            _ = until(&mut current, |current| *current > this.number()) => break Some(NORMAL),
            _ = sleep_until(heard + SILENCE) => break None,
            _ = ping.tick() => {
                let sent = timeout(SEND_LIMIT, socket.send(Frame::Ping(Default::default()))).await;
                if !matches!(sent, Ok(Ok(()))) {
                    break None;
                }
            }
            frame = socket.recv() => match frame {
                Some(Ok(frame)) => {
                    heard = Instant::now();
                    receive(&shared, this, frame);
                }
                // The mod leaves by dropping the connection: that is normal.
                Some(Err(_)) | None => break None,
            },
        }
    };
    {
        let now = shared.now();
        shared.lock().players.ended(this, now);
    }
    shared
        .log
        .line(&format!("{name}: The mod's connection ended."));
    if close.is_some() {
        close_and_drain(socket, close).await;
    }
}

/// Like `wait_for`, without keeping its lock guard, which may not live across an `await`.
async fn until<T>(receiver: &mut watch::Receiver<T>, wanted: impl FnMut(&T) -> bool) {
    // It fails only when the sender is gone, and `Shared` holds it.
    let _ = receiver.wait_for(wanted).await;
}

fn hello(shared: &Shared, text: &str) -> First {
    if text.len() > MAX_HELLO {
        return First::Close(PROTOCOL_ERROR);
    }
    // The error is dropped: it can quote the token.
    match serde_json::from_str::<Message>(text) {
        Ok(Message::Hello { v: 1, token, .. }) => match shared.roster.find(&token) {
            Some(player) => First::Good(player),
            None => {
                let now = shared.now();
                if shared.lock().refused_token.allow("token", now) {
                    shared.log.line("A token was refused.");
                }
                First::Close(POLICY)
            }
        },
        _ => First::Close(PROTOCOL_ERROR),
    }
}

/// One frame from the mod after its `hello`.
fn receive(shared: &Shared, connection: Connection, frame: Frame) {
    let name = shared.roster.name(connection.player());
    let ignored = || format!("{name}: Ignored a message from the mod.");
    let message = match frame {
        Frame::Text(text) => serde_json::from_str::<Message>(text.as_str()).ok(),
        Frame::Binary(_) => None,
        // The library answers these itself.
        Frame::Ping(_) | Frame::Pong(_) | Frame::Close(_) => return,
    };
    let now = shared.now();
    let mut inner = shared.lock();
    match message {
        Some(Message::Snapshot { v: 1, data, .. }) => {
            match inner.players.on_snapshot(connection, now, data) {
                Some(events) => shared.pass_on(&mut inner, events),
                None => shared.ignore(&mut inner, &ignored()),
            }
        }
        Some(Message::Event { v: 1, data, .. }) => {
            match inner.players.alert(connection, now, &data) {
                Alert::PassOn(event) => shared.pass_on(&mut inner, [*event]),
                Alert::Refused => {
                    let line = format!("{name}: Dropped an alert the hub cannot take.");
                    shared.ignore(&mut inner, &line);
                }
                Alert::Repeated | Alert::Stale | Alert::Nowhere => {}
            }
        }
        _ => shared.ignore(&mut inner, &ignored()),
    }
}

/// Sends a close, when there is one to send, then reads and drops until the other side has closed. Without
/// that the mod can see a lost connection and not the status. 5 seconds in all.
async fn close_and_drain(mut socket: WebSocket, status: Option<u16>) {
    let until = Instant::now() + CLOSE_LIMIT;
    if let Some(code) = status {
        let close = Frame::Close(Some(CloseFrame {
            code,
            reason: Default::default(),
        }));
        // A failed send changes nothing: the reading below still empties the pipe.
        let _ = timeout_at(until, socket.send(close)).await;
    }
    while let Ok(Some(Ok(_))) = timeout_at(until, socket.recv()).await {}
}
