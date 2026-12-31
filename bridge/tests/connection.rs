//! A fake mod that speaks real WebSocket through `tokio::io::duplex`, and a fake hub behind the trait.
//! Time is paused: it moves only when every task waits.

mod common;

use common::{
    ALICE_ID, ALICE_TOKEN, BOB_TOKEN, CARD_TOKEN, CHARACTER, INTERACTION_TOKEN, MOD_TOKEN, NICK,
    NOTIFY_TOKEN, OWNER_ID, SIGNED_AT, USER_NAME, alert, answer_embed, answer_text, command,
    example, marked_snapshot, markers, sign, signing_key, snapshot,
};
use futures_util::{SinkExt, StreamExt};
use melvor_bridge::Token;
use melvor_bridge::hub::Hub;
use melvor_bridge::log::Log;
use melvor_bridge::queue::Answer;
use melvor_bridge::server::{Bridge, Tasks};
use melvor_bridge::settings::{Discord, PlayerToken};
use serde_json::{Value, json};
use std::collections::VecDeque;
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt, DuplexStream, duplex};
use tokio::time::{Instant, sleep, timeout};
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tokio_tungstenite::tungstenite::{Error, Message};
use tokio_tungstenite::{WebSocketStream, client_async};

type Mod = WebSocketStream<DuplexStream>;

const PIPE: usize = 64 * 1024;
/// In made-up time. The one-second tick keeps the clock moving, so a wait without a limit would never end.
const WAIT: Duration = Duration::from_secs(30);
const WRONG_TOKEN: &str = "made-up-wrong-token-2222222222222222222";

/// What the fake hub does with the next post.
#[derive(Clone, Copy)]
enum Reply {
    Status(u16),
    Never,
}

#[derive(Clone, Default)]
struct FakeHub {
    posts: Arc<Mutex<Vec<(Instant, Value)>>>,
    replies: Arc<Mutex<VecDeque<Reply>>>,
}

impl Hub for FakeHub {
    async fn post(&self, body: Vec<u8>) -> Answer {
        let event = serde_json::from_slice(&body).unwrap();
        self.posts.lock().unwrap().push((Instant::now(), event));
        let reply = self.replies.lock().unwrap().pop_front();
        match reply.unwrap_or(Reply::Status(202)) {
            Reply::Status(status) => Answer::Status {
                status,
                retry_after: None,
            },
            Reply::Never => std::future::pending().await,
        }
    }
}

struct Rig {
    bridge: Bridge,
    tasks: Option<Tasks>,
    hub: FakeHub,
    lines: Arc<Mutex<Vec<String>>>,
}

/// Every test ends by looking through the log and what the hub got.
impl Drop for Rig {
    fn drop(&mut self) {
        if std::thread::panicking() {
            return;
        }
        let lines = self.lines.lock().unwrap().join("\n");
        for secret in [
            MOD_TOKEN,
            NOTIFY_TOKEN,
            WRONG_TOKEN,
            ALICE_TOKEN,
            BOB_TOKEN,
            CARD_TOKEN,
            CHARACTER,
            "ExampleFood",
            "nonsense",
            OWNER_ID,
            ALICE_ID,
            UNKNOWN_ID,
            INTERACTION_TOKEN,
            USER_NAME,
            NICK,
        ]
        .into_iter()
        .map(str::to_owned)
        .chain(markers("Owner"))
        .chain(markers("Alice"))
        {
            assert!(!lines.contains(&secret), "{secret} is in the log:\n{lines}");
        }
        for (_, event) in self.hub.posts.lock().unwrap().iter() {
            let event = event.to_string();
            for token in [MOD_TOKEN, NOTIFY_TOKEN, ALICE_TOKEN, BOB_TOKEN, CARD_TOKEN] {
                assert!(!event.contains(token));
            }
        }
    }
}

impl Rig {
    /// With the owner alone.
    fn new() -> Rig {
        Rig::with(&[])
    }

    /// With other players, as names and tokens.
    fn with(players: &[(&str, &str)]) -> Rig {
        Rig::build(players, None, Some(CARD_TOKEN))
    }

    /// With the owner alone and the card off.
    fn without_card() -> Rig {
        Rig::build(&[], None, None)
    }

    /// With `/discord` on, for the owner and alice.
    fn with_discord() -> Rig {
        let users = [(OWNER_ID, "owner"), (ALICE_ID, "alice")]
            .map(|(id, name)| (id.parse().unwrap(), name.to_owned()));
        let discord = Discord {
            public_key: signing_key().verifying_key(),
            users: users.to_vec(),
        };
        Rig::build(&ALICE, Some(discord), Some(CARD_TOKEN))
    }

    fn build(players: &[(&str, &str)], discord: Option<Discord>, card: Option<&str>) -> Rig {
        let players = players.iter().map(|(name, token)| PlayerToken {
            name: (*name).to_owned(),
            token: Token::new(*token),
        });
        let lines = Arc::new(Mutex::new(Vec::new()));
        let collect = lines.clone();
        let log = Log::to(move |line| collect.lock().unwrap().push(line.to_owned()));
        let bridge = Bridge::new(
            Token::new(MOD_TOKEN),
            players.collect(),
            discord,
            card.map(Token::new),
            Duration::from_secs(300),
            Duration::from_secs(1_798_507_200),
            log,
        );
        let hub = FakeHub::default();
        let tasks = Some(bridge.start(hub.clone()));
        Rig {
            bridge,
            tasks,
            hub,
            lines,
        }
    }

    /// A raw connection, as cloudflared would open it.
    async fn open(&self, pipe: usize) -> DuplexStream {
        let (near, far) = duplex(pipe);
        let admitted = timeout(WAIT, self.bridge.admit());
        let admitted = admitted.await.expect("no room in the HTTP part");
        self.bridge.serve(admitted, far);
        near
    }

    /// A raw connection to the card's listener.
    async fn open_card(&self) -> DuplexStream {
        let (near, far) = duplex(PIPE);
        let admitted = timeout(WAIT, self.bridge.admit_card());
        let admitted = admitted.await.expect("no room for the card");
        self.bridge.serve_card(admitted, far);
        near
    }

    async fn websocket(&self, pipe: usize) -> Mod {
        let stream = self.open(pipe).await;
        let upgraded = timeout(WAIT, client_async("ws://bridge.test/", stream)).await;
        upgraded.expect("no answer").expect("no upgrade").0
    }

    async fn status(&self, origin: Option<&str>) -> u16 {
        let mut request = "ws://bridge.test/".into_client_request().unwrap();
        if let Some(origin) = origin {
            request
                .headers_mut()
                .insert("origin", origin.parse().unwrap());
        }
        let stream = self.open(PIPE).await;
        let answer = timeout(WAIT, client_async(request, stream)).await;
        match answer.expect("no answer") {
            Ok(_) => 101,
            Err(Error::Http(response)) => response.status().as_u16(),
            Err(error) => panic!("{error}"),
        }
    }

    async fn connect(&self) -> Mod {
        self.connect_as(MOD_TOKEN).await
    }

    async fn connect_as(&self, token: &str) -> Mod {
        let mut mod_ = self.websocket(PIPE).await;
        send(&mut mod_, hello(token)).await;
        settle().await;
        mod_
    }

    fn posts(&self) -> Vec<Value> {
        let posts = self.hub.posts.lock().unwrap();
        posts.iter().map(|(_, event)| event.clone()).collect()
    }

    fn times(&self) -> Vec<Instant> {
        self.hub.posts.lock().unwrap().iter().map(|p| p.0).collect()
    }

    fn titles(&self) -> Vec<String> {
        let posts = self.posts();
        posts
            .iter()
            .map(|e| e["title"].as_str().unwrap().to_owned())
            .collect()
    }

    fn count(&self, line: &str) -> usize {
        let lines = self.lines.lock().unwrap();
        lines.iter().filter(|l| l.contains(line)).count()
    }

    /// The `taken_at` of a player's newest snapshot.
    fn taken_at(&self, name: &str) -> String {
        let data = self.bridge.snapshot(name).expect("no snapshot").data;
        data["taken_at"].as_str().unwrap().to_owned()
    }

    fn reply(&self, reply: Reply) {
        self.hub.replies.lock().unwrap().push_back(reply);
    }
}

/// Lets every task do what it can.
async fn settle() {
    sleep(Duration::from_millis(10)).await;
}

fn hello(token: &str) -> Value {
    let mut hello = example("hello.json");
    hello["token"] = json!(token);
    hello
}

fn event(data: Value) -> Value {
    let mut message = example("food-low-event.json");
    message["data"] = data;
    message
}

fn snapshot_message(data: Value) -> Value {
    let mut message = example("snapshot.json");
    message["data"] = data;
    message
}

fn food(id: &str) -> Value {
    event(alert(id, "food", "open"))
}

async fn send(mod_: &mut Mod, message: Value) {
    let text = Message::text(message.to_string());
    mod_.send(text).await.unwrap();
}

/// The status of the close that the bridge sends.
async fn closed(mod_: &mut Mod) -> u16 {
    let read = async {
        loop {
            match mod_.next().await {
                Some(Ok(Message::Close(Some(frame)))) => return u16::from(frame.code),
                Some(Ok(_)) => {}
                other => panic!("no close: {other:?}"),
            }
        }
    };
    let status = timeout(Duration::from_secs(60), read)
        .await
        .expect("not closed");
    // Answers the close, as a real client does.
    let _ = timeout(Duration::from_secs(1), mod_.next()).await;
    status
}

/// Waits until the connection is over, however it ends.
async fn over(mod_: &mut Mod) {
    let read = async { while let Some(Ok(_)) = mod_.next().await {} };
    timeout(Duration::from_secs(120), read)
        .await
        .expect("still open");
}

/// Stays connected for a while, as the mod does: it pings, and reads what comes.
async fn stay(mod_: &mut Mod, seconds: u64) {
    let until = Instant::now() + Duration::from_secs(seconds);
    while Instant::now() < until {
        mod_.send(Message::Ping(Default::default())).await.unwrap();
        let step = (until - Instant::now()).min(Duration::from_secs(10));
        let read = async { while let Some(Ok(_)) = mod_.next().await {} };
        assert!(timeout(step, read).await.is_err(), "the connection ended");
    }
}

#[tokio::test(start_paused = true)]
async fn a_right_token() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    send(&mut mod_, food("a:food:1")).await;
    settle().await;
    assert_eq!(rig.posts()[0]["id"], "a:food:1");
    assert_eq!(rig.count("A mod connected."), 1);
    assert_eq!(rig.count("Passed on combat.food_low (open)."), 1);
}

#[tokio::test(start_paused = true)]
async fn a_wrong_token_is_told_even_when_more_was_sent() {
    let rig = Rig::new();
    let mut intruder = rig.websocket(256).await;
    send(&mut intruder, hello(WRONG_TOKEN)).await;
    for number in 0..50 {
        send(&mut intruder, food(&format!("nonsense:{number}"))).await;
    }
    assert_eq!(closed(&mut intruder).await, 1008);
    let mut again = rig.websocket(PIPE).await;
    send(&mut again, hello(WRONG_TOKEN)).await;
    assert_eq!(closed(&mut again).await, 1008);
    assert!(rig.posts().is_empty());
    assert_eq!(rig.count("A token was refused."), 1);
}

#[tokio::test(start_paused = true)]
async fn without_the_token_nothing_changes() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    send(&mut mod_, snapshot_message(snapshot("t1"))).await;
    settle().await;
    let started = Instant::now();
    stay(&mut mod_, 100).await;
    let kept = rig.bridge.snapshot("owner").unwrap().data;

    let firsts = [
        hello(WRONG_TOKEN),
        food("nonsense:1"),
        snapshot_message(snapshot("t2")),
    ];
    for first in firsts {
        let mut intruder = rig.websocket(PIPE).await;
        send(&mut intruder, first).await;
        // The bridge may have closed already.
        for message in [food("nonsense:2"), snapshot_message(snapshot("t3"))] {
            let _ = intruder.send(Message::text(message.to_string())).await;
        }
        over(&mut intruder).await;
    }
    assert_eq!(rig.titles(), ["\u{1f3ae} Melvor Idle 2 is running again"]);
    assert_eq!(rig.bridge.snapshot("owner").unwrap().data, kept);

    send(&mut mod_, food("a:food:1")).await;
    settle().await;
    assert_eq!(rig.posts().len(), 2);
    stay(&mut mod_, 220).await;
    let gone = rig.times()[2] - started;
    assert_eq!(rig.titles()[2], "\u{1f4a4} Melvor Idle 2 has stopped");
    assert!((299..=301).contains(&gone.as_secs()), "{gone:?}");

    // Nor does it put off the time without a connection.
    drop(mod_);
    let dropped = Instant::now();
    sleep(Duration::from_secs(200)).await;
    let mut intruder = rig.websocket(PIPE).await;
    send(&mut intruder, hello(WRONG_TOKEN)).await;
    over(&mut intruder).await;
    sleep(Duration::from_secs(150)).await;
    assert_eq!(rig.titles()[3], "\u{1f4a4} The game is gone");
    assert!((299..=302).contains(&(rig.times()[3] - dropped).as_secs()));
}

#[tokio::test(start_paused = true)]
async fn no_hello_in_time() {
    let rig = Rig::new();
    let mut quiet = rig.websocket(PIPE).await;
    let started = Instant::now();
    assert_eq!(closed(&mut quiet).await, 1002);
    assert_eq!(started.elapsed().as_secs(), 10);

    // Pings do not move the deadline.
    let mut pinging = rig.websocket(PIPE).await;
    let started = Instant::now();
    let status = loop {
        pinging
            .send(Message::Ping(Default::default()))
            .await
            .unwrap();
        match timeout(Duration::from_secs(1), pinging.next()).await {
            Ok(Some(Ok(Message::Close(Some(frame))))) => break u16::from(frame.code),
            Ok(_) => sleep(Duration::from_secs(1)).await,
            Err(_) => {}
        }
    };
    assert_eq!(status, 1002);
    assert!((10..=12).contains(&started.elapsed().as_secs()));
}

#[tokio::test(start_paused = true)]
async fn something_else_first() {
    let rig = Rig::new();
    let mut version = hello(MOD_TOKEN);
    version["v"] = json!(2);
    let mut long = hello(MOD_TOKEN);
    long["session"] = json!("a".repeat(4 * 1024));
    let firsts = [
        Message::text(food("nonsense:1").to_string()),
        Message::text(snapshot_message(Value::Null).to_string()),
        Message::binary(hello(MOD_TOKEN).to_string().into_bytes()),
        Message::text("{ nonsense"),
        Message::text(version.to_string()),
        Message::text(long.to_string()),
    ];
    for first in firsts {
        let mut client = rig.websocket(PIPE).await;
        client.send(first).await.unwrap();
        assert_eq!(closed(&mut client).await, 1002);
    }
    assert!(rig.posts().is_empty());
    assert_eq!(rig.count("A mod connected."), 0);
}

#[tokio::test(start_paused = true)]
async fn over_64_kb_before_the_hello() {
    let rig = Rig::new();
    let mut client = rig.websocket(PIPE).await;
    let _ = client.send(Message::text("a".repeat(65 * 1024))).await;
    let started = Instant::now();
    over(&mut client).await;
    assert!(started.elapsed() < Duration::from_secs(5));
}

#[tokio::test(start_paused = true)]
async fn http_before_the_upgrade() {
    let rig = Rig::new();
    for origin in ["http://example.com", "null", ""] {
        assert_eq!(rig.status(Some(origin)).await, 403);
    }
    assert_eq!(rig.status(None).await, 101);

    let get = async |path: &str| {
        let mut stream = rig.open(PIPE).await;
        let request = format!("GET {path} HTTP/1.1\r\nHost: bridge.test\r\n\r\n");
        stream.write_all(request.as_bytes()).await.unwrap();
        let mut answer = String::new();
        let read = stream.read_to_string(&mut answer);
        timeout(WAIT, read).await.expect("not closed").unwrap();
        answer
    };
    let health = get("/healthz").await;
    assert!(health.starts_with("HTTP/1.1 200"));
    let version = env!("CARGO_PKG_VERSION");
    assert!(health.ends_with(&format!(
        "\r\n\r\n{{\"ok\":true,\"version\":\"{version}\"}}"
    )));
    let lower = health.to_ascii_lowercase();
    assert!(lower.contains("\r\ncontent-type: application/json\r\n"));
    assert!(health.to_ascii_lowercase().contains("connection: close"));
    for path in ["/snapshot", "/status", "/healthz/x"] {
        assert!(get(path).await.starts_with("HTTP/1.1 404"), "{path}");
    }
}

#[tokio::test(start_paused = true)]
async fn slow_headers_are_cut_and_64_fill_the_http_part() {
    let rig = Rig::new();
    let mut slow = Vec::new();
    for _ in 0..64 {
        let mut stream = rig.open(PIPE).await;
        stream.write_all(b"GET / HTTP/1.1\r\n").await.unwrap();
        slow.push(stream);
    }
    let started = Instant::now();
    // The next one waits for room.
    assert_eq!(rig.status(None).await, 101);
    assert_eq!(started.elapsed().as_secs(), 10);
    for mut stream in slow {
        let mut rest = Vec::new();
        let read = stream.read_to_end(&mut rest);
        timeout(Duration::from_secs(1), read)
            .await
            .unwrap()
            .unwrap();
    }

    // Dropped during the HTTP part: the room comes back at once.
    for _ in 0..80 {
        let mut stream = rig.open(PIPE).await;
        stream.write_all(b"GET / HTTP/1.1\r\n").await.unwrap();
    }
    let started = Instant::now();
    drop(rig.connect().await);
    assert!(started.elapsed() < Duration::from_secs(1));
}

#[tokio::test(start_paused = true)]
async fn the_17th_waiting_connection_and_places_that_come_back() {
    let rig = Rig::new();
    let mut waiting = Vec::new();
    for _ in 0..16 {
        waiting.push(rig.websocket(PIPE).await);
    }
    assert_eq!(rig.status(None).await, 503);
    // Too slow.
    for client in &mut waiting {
        assert_eq!(closed(client).await, 1002);
    }
    drop(waiting);
    settle().await;

    for _ in 0..20 {
        // A good hello and then a drop, a wrong token, something else first, and a drop right after the upgrade.
        rig.connect().await;
        for first in [hello(WRONG_TOKEN), food("nonsense:1")] {
            let mut client = rig.websocket(PIPE).await;
            send(&mut client, first).await;
            over(&mut client).await;
        }
        drop(rig.websocket(PIPE).await);
        settle().await;
    }
    let mut waiting = Vec::new();
    for _ in 0..16 {
        waiting.push(rig.websocket(PIPE).await);
    }
    assert_eq!(rig.status(None).await, 503);
}

#[tokio::test(start_paused = true)]
async fn a_good_hello_gives_the_place_back_at_once() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    let mut waiting = Vec::new();
    for _ in 0..16 {
        waiting.push(rig.websocket(PIPE).await);
    }
    assert_eq!(rig.status(None).await, 503);
    send(&mut mod_, food("a:food:1")).await;
    settle().await;
    assert_eq!(rig.posts().len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_second_mod_replaces_the_first() {
    let rig = Rig::new();
    let mut first = rig.connect().await;
    let mut second = rig.connect().await;
    assert_eq!(closed(&mut first).await, 1000);
    send(&mut second, food("a:food:1")).await;
    settle().await;
    assert_eq!(rig.posts().len(), 1);
}

#[tokio::test(start_paused = true)]
async fn connect_drop_reconnect() {
    let rig = Rig::new();
    let mut first = rig.connect().await;
    send(&mut first, food("a:food:1")).await;
    settle().await;
    drop(first);
    settle().await;
    assert_eq!(rig.count("The mod's connection ended."), 1);

    let mut second = rig.connect().await;
    send(&mut second, food("a:food:1")).await;
    send(&mut second, event(alert("a:bank:2", "bank", "open"))).await;
    settle().await;
    let ids: Vec<Value> = rig.posts().iter().map(|e| e["id"].clone()).collect();
    assert_eq!(ids, ["a:food:1", "a:bank:2"]);
}

#[tokio::test(start_paused = true)]
async fn nonsense_after_hello_is_survived() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    let mut unknown = food("nonsense:1");
    unknown["type"] = json!("nonsense");
    let mut version = food("nonsense:2");
    version["v"] = json!(2);
    let response = example("status-response.json");
    for text in [
        "{ nonsense".to_owned(),
        unknown.to_string(),
        version.to_string(),
        hello(MOD_TOKEN).to_string(),
        response.to_string(),
        snapshot_message(json!({ "nonsense": 1 })).to_string(),
    ] {
        mod_.send(Message::text(text)).await.unwrap();
    }
    let binary = food("nonsense:3").to_string().into_bytes();
    mod_.send(Message::binary(binary)).await.unwrap();

    for (key, value) in [
        ("service", json!("nonsense")),
        ("dedupe_key", json!("nonsense:food")),
        ("dedupe_key", json!(1)),
        ("state", json!(1)),
        ("id", json!("a".repeat(201))),
        (
            "dedupe_key",
            json!(format!("melvor-idle-2:{}", "a".repeat(200))),
        ),
        ("dedupe_key", json!("melvor-idle-2:game")),
        ("title", Value::Null),
    ] {
        let mut data = alert("nonsense:4", "food", "open");
        data[key] = value;
        send(&mut mod_, event(data)).await;
    }
    settle().await;
    assert!(rig.posts().is_empty());
    assert_eq!(rig.count("Ignored a message from the mod."), 1);
    assert_eq!(rig.count("Dropped an alert"), 1);

    send(&mut mod_, food("a:food:1")).await;
    settle().await;
    assert_eq!(rig.posts().len(), 1);

    let _ = mod_.send(Message::text("a".repeat(65 * 1024))).await;
    over(&mut mod_).await;
    assert_eq!(rig.count("The mod's connection ended."), 1);
}

#[tokio::test(start_paused = true)]
async fn pings_are_answered_at_once() {
    let rig = Rig::new();
    let pong = async |client: &mut Mod| {
        client
            .send(Message::Ping(Default::default()))
            .await
            .unwrap();
        let read = async { while !matches!(client.next().await, Some(Ok(Message::Pong(_)))) {} };
        timeout(Duration::from_secs(1), read)
            .await
            .expect("no pong");
    };
    let mut mod_ = rig.websocket(PIPE).await;
    pong(&mut mod_).await;
    send(&mut mod_, hello(MOD_TOKEN)).await;
    pong(&mut mod_).await;
    rig.reply(Reply::Never);
    send(&mut mod_, food("a:food:1")).await;
    settle().await;
    pong(&mut mod_).await;
}

#[tokio::test(start_paused = true)]
async fn unread_pongs_do_not_pile_up() {
    let rig = Rig::new();
    let mut client = rig.websocket(1024).await;
    for _ in 0..20_000 {
        let ping = Message::Ping(vec![0; 125].into());
        client.send(ping).await.unwrap();
    }
    let mut pongs = 0;
    while let Ok(Some(Ok(message))) = timeout(Duration::from_secs(1), client.next()).await {
        pongs += u32::from(matches!(message, Message::Pong(_)));
    }
    assert!(pongs < 2000, "{pongs}");
}

#[tokio::test(start_paused = true)]
async fn sixty_seconds_of_silence_end_it() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    sleep(Duration::from_secs(59)).await;
    assert_eq!(rig.count("The mod's connection ended."), 0);
    sleep(Duration::from_secs(2)).await;
    assert_eq!(rig.count("The mod's connection ended."), 1);
    over(&mut mod_).await;

    // The bridge pings, and the answers are enough.
    let mut mod_ = rig.connect().await;
    let mut pings = 0;
    let read = async {
        while let Some(Ok(message)) = mod_.next().await {
            pings += u32::from(matches!(message, Message::Ping(_)));
        }
    };
    assert!(timeout(Duration::from_secs(205), read).await.is_err());
    assert_eq!(pings, 10);
}

#[tokio::test(start_paused = true)]
async fn a_failed_post_is_tried_again_with_the_same_id() {
    let rig = Rig::new();
    rig.reply(Reply::Status(500));
    rig.reply(Reply::Never);
    let mut mod_ = rig.connect().await;
    send(&mut mod_, food("a:food:1")).await;
    stay(&mut mod_, 30).await;
    let posts = rig.posts();
    assert_eq!(posts.len(), 3);
    assert!(posts.iter().all(|event| event["id"] == "a:food:1"));
    let times = rig.times();
    assert_eq!((times[1] - times[0]).as_secs(), 2);
    // 10 seconds without an answer, then a pause of 4.
    assert_eq!((times[2] - times[1]).as_secs(), 14);
    assert_eq!(rig.count("The hub takes alerts again."), 1);
}

#[tokio::test(start_paused = true)]
async fn a_body_reaches_the_hub_and_not_the_log() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    let mut data = alert("a:food:1", "food", "open");
    data["body"] = json!("made-up-body-marker");
    send(&mut mod_, event(data)).await;
    stay(&mut mod_, 1300).await;
    let posts = rig.posts();
    assert_eq!(posts.len(), 2);
    for post in posts {
        assert_eq!(post["body"], "made-up-body-marker");
        assert_eq!(post["fields"], json!({}));
    }
    assert_eq!(rig.count("made-up-body-marker"), 0);
}

#[tokio::test(start_paused = true)]
async fn a_thirty_second_check_after_reconnecting() {
    let rig = Rig::new();
    let mut first = rig.connect().await;
    send(&mut first, food("a:food:1")).await;
    send(&mut first, event(alert("a:bank:2", "bank", "open"))).await;
    settle().await;
    drop(first);
    let mut second = rig.connect().await;
    send(&mut second, food("a:food:1")).await;
    stay(&mut second, 60).await;
    assert_eq!(rig.posts().len(), 3);
    assert_eq!(rig.titles()[2], "\u{2705} No longer reported");
    assert!(
        rig.posts()[2]["dedupe_key"]
            .as_str()
            .unwrap()
            .ends_with(":bank")
    );
}

#[tokio::test(start_paused = true)]
async fn an_open_alert_of_the_owners_is_renewed() {
    let rig = Rig::with(&ALICE);
    let mut owner = rig.connect().await;
    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    send(&mut owner, food("a:food:1")).await;
    send(&mut alice, event(alert("b:bank:1", "bank", "open"))).await;
    tokio::join!(stay(&mut owner, 1300), stay(&mut alice, 1300));

    let mut posts = rig.posts();
    assert_eq!(posts.len(), 2);
    assert_ne!(posts[0]["id"], posts[1]["id"]);
    for post in &mut posts {
        assert_eq!(post["expires_in_seconds"], 7200);
        post.as_object_mut().unwrap().remove("id");
    }
    assert_eq!(posts[0], posts[1]);
    assert_eq!(rig.count("Passed on combat.food_low (open)."), 1);
    assert_eq!(rig.count("Renewed combat.food_low."), 1);
    assert_eq!(rig.count("Renewed"), 1);
}

#[tokio::test(start_paused = true)]
async fn many_due_at_once_are_renewed_one_for_each_tick() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    for number in 0..30 {
        let data = alert(&format!("a:x:{number}"), &format!("n{number}"), "open");
        send(&mut mod_, event(data)).await;
    }
    stay(&mut mod_, 1195).await;
    assert_eq!(rig.count("Renewed"), 0);
    stay(&mut mod_, 15).await;
    let renewed = rig.count("Renewed");
    assert!((1..30).contains(&renewed), "{renewed}");
    stay(&mut mod_, 30).await;
    assert_eq!(rig.count("Renewed"), 30);
}

#[tokio::test(start_paused = true)]
async fn a_renewal_does_not_log_what_is_no_kind() {
    let rig = Rig::new();
    let mut mod_ = rig.connect().await;
    let mut data = alert("a:food:1", "food", "open");
    data["kind"] = json!("combat.food\nnonsense");
    send(&mut mod_, event(data)).await;
    stay(&mut mod_, 1300).await;
    assert_eq!(rig.posts().len(), 2);
    assert_eq!(rig.count("Renewed other."), 1);
}

#[tokio::test(start_paused = true)]
async fn stopping_closes_with_1001_and_empties_the_queue() {
    let mut rig = Rig::new();
    let mut mod_ = rig.connect().await;
    send(&mut mod_, food("a:food:1")).await;
    send(&mut mod_, event(alert("a:bank:2", "bank", "open"))).await;
    settle().await;
    let started = Instant::now();
    let tasks = rig.tasks.take().unwrap();
    let (status, ()) = tokio::join!(closed(&mut mod_), rig.bridge.stop(tasks));
    assert_eq!(status, 1001);
    assert_eq!(rig.posts().len(), 2);
    assert!(started.elapsed() < Duration::from_secs(5));
    assert_eq!(rig.count("It is lost."), 0);
}

#[tokio::test(start_paused = true)]
async fn stopping_waits_5_seconds_for_a_hub_that_does_not_answer() {
    let mut rig = Rig::new();
    rig.reply(Reply::Never);
    let mut mod_ = rig.connect().await;
    send(&mut mod_, food("a:food:1")).await;
    settle().await;
    let started = Instant::now();
    let tasks = rig.tasks.take().unwrap();
    let (_, ()) = tokio::join!(closed(&mut mod_), rig.bridge.stop(tasks));
    assert_eq!(started.elapsed().as_secs(), 5);
    assert_eq!(rig.count("It is lost."), 1);
}

const ALICE: [(&str, &str); 1] = [("alice", ALICE_TOKEN)];

async fn snap(mod_: &mut Mod, taken_at: &str) {
    send(mod_, snapshot_message(snapshot(taken_at))).await;
    settle().await;
}

/// The status of the bridge's close, without answering it.
async fn close_unanswered(mod_: &mut Mod) -> u16 {
    let read = async {
        loop {
            match mod_.next().await {
                Some(Ok(Message::Close(Some(frame)))) => return u16::from(frame.code),
                Some(Ok(_)) => {}
                other => panic!("no close: {other:?}"),
            }
        }
    };
    timeout(Duration::from_secs(1), read)
        .await
        .expect("not closed")
}

#[tokio::test(start_paused = true)]
async fn two_players_at_once() {
    let rig = Rig::with(&ALICE);
    let mut owner = rig.connect().await;
    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    snap(&mut owner, "owner-1").await;
    snap(&mut alice, "alice-1").await;
    assert_eq!(rig.taken_at("owner"), "owner-1");
    assert_eq!(rig.taken_at("alice"), "alice-1");

    let mut second = rig.connect().await;
    assert_eq!(closed(&mut owner).await, 1000);
    assert_eq!(rig.taken_at("alice"), "alice-1");
    snap(&mut alice, "alice-2").await;
    assert_eq!(rig.taken_at("alice"), "alice-2");

    let mut alice_again = rig.connect_as(ALICE_TOKEN).await;
    assert_eq!(closed(&mut alice).await, 1000);
    assert_eq!(rig.taken_at("owner"), "owner-1");
    snap(&mut second, "owner-2").await;
    assert_eq!(rig.taken_at("owner"), "owner-2");
    snap(&mut alice_again, "alice-3").await;
    assert_eq!(rig.taken_at("alice"), "alice-3");

    assert!(rig.bridge.snapshot("nobody").is_none());
    assert_eq!(rig.count("owner: A mod connected."), 2);
    assert_eq!(rig.count("alice: A mod connected."), 2);
    assert_eq!(rig.count("owner: The mod's connection ended."), 1);
    assert_eq!(rig.count("alice: The mod's connection ended."), 1);
}

#[tokio::test(start_paused = true)]
async fn the_other_players_alerts_go_nowhere() {
    let rig = Rig::with(&ALICE);
    let mut owner = rig.connect().await;
    send(&mut owner, food("a:food:1")).await;
    settle().await;

    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    let mut death = alert("b:death:1", "x", "open");
    death["state"] = Value::Null;
    death["dedupe_key"] = Value::Null;
    for data in [
        death,
        alert("b:food:2", "food", "open"),
        alert("b:food:3", "food", "resolved"),
        alert("a:food:1", "food", "open"),
        alert("a:food:1", "food", "resolved"),
        json!("nonsense"),
        json!({ "nonsense": [1] }),
    ] {
        send(&mut alice, event(data)).await;
    }
    snap(&mut alice, "alice-1").await;
    send(&mut alice, snapshot_message(Value::Null)).await;
    snap(&mut alice, "alice-2").await;
    // No fresh snapshot for longer than the set time.
    tokio::join!(stay(&mut owner, 400), stay(&mut alice, 400));
    drop(alice);
    stay(&mut owner, 400).await;
    assert_eq!(rig.titles(), ["Low food: 18 left"]);

    send(&mut owner, event(alert("a:food:4", "food", "resolved"))).await;
    settle().await;
    assert_eq!(rig.posts()[1]["id"], "a:food:4");
    assert_eq!(rig.posts().len(), 2);
    let lines = rig.lines.lock().unwrap().clone();
    let named: Vec<&String> = lines.iter().filter(|l| l.contains("alice")).collect();
    assert_eq!(
        named,
        [
            "alice: A mod connected.",
            "alice: The mod's connection ended."
        ]
    );
    assert_eq!(rig.count("Passed on"), 2);
    assert_eq!(rig.count("Dropped"), 0);
}

#[tokio::test(start_paused = true)]
async fn the_owners_alerts_arrive_once_while_another_floods() {
    let rig = Rig::with(&ALICE);
    let mut owner = rig.connect().await;
    send(&mut owner, food("a:food:1")).await;
    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    for number in 0..100 {
        send(&mut alice, food(&format!("a:food:{number}"))).await;
        let nonsense = Message::text("{ nonsense");
        alice.send(nonsense).await.unwrap();
        snap(&mut alice, &format!("alice-{number}")).await;
    }
    send(&mut owner, event(alert("a:bank:2", "bank", "open"))).await;
    owner.send(Message::text("{ nonsense")).await.unwrap();
    settle().await;
    drop(alice);
    send(&mut owner, event(alert("a:x:3", "x", "open"))).await;
    settle().await;
    let ids: Vec<Value> = rig.posts().iter().map(|e| e["id"].clone()).collect();
    assert_eq!(ids, ["a:food:1", "a:bank:2", "a:x:3"]);
    assert_eq!(rig.count("alice: Ignored a message from the mod."), 1);
    assert_eq!(rig.count("owner: Ignored a message from the mod."), 1);
}

#[tokio::test(start_paused = true)]
async fn a_token_that_fits_nobody_while_two_are_connected() {
    let rig = Rig::with(&[("alice", ALICE_TOKEN), ("bob", BOB_TOKEN)]);
    let mut owner = rig.connect().await;
    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    let mut intruder = rig.connect_as(WRONG_TOKEN).await;
    assert_eq!(closed(&mut intruder).await, 1008);
    snap(&mut owner, "owner-1").await;
    snap(&mut alice, "alice-1").await;
    assert_eq!(rig.taken_at("owner"), "owner-1");
    assert_eq!(rig.taken_at("alice"), "alice-1");
    assert!(rig.bridge.snapshot("bob").is_none());
    let lines = rig.lines.lock().unwrap().clone();
    assert!(lines.contains(&"A token was refused.".to_owned()));
}

#[tokio::test(start_paused = true)]
async fn stopping_closes_every_player_with_1001() {
    let mut rig = Rig::with(&ALICE);
    let mut owner = rig.connect().await;
    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    let tasks = rig.tasks.take().unwrap();
    let (first, second, ()) = tokio::join!(
        closed(&mut owner),
        closed(&mut alice),
        rig.bridge.stop(tasks)
    );
    assert_eq!((first, second), (1001, 1001));
}

#[tokio::test(start_paused = true)]
async fn four_connections_of_one_player_at_most() {
    const REFUSED: &str = "alice: Refused a connection, too many are open.";
    let rig = Rig::with(&ALICE);
    let started = Instant::now();
    let mut alices = vec![rig.connect_as(ALICE_TOKEN).await];
    for _ in 0..3 {
        let next = rig.connect_as(ALICE_TOKEN).await;
        assert_eq!(close_unanswered(alices.last_mut().unwrap()).await, 1000);
        alices.push(next);
    }
    let mut fifth = rig.connect_as(ALICE_TOKEN).await;
    assert_eq!(closed(&mut fifth).await, 1013);
    snap(alices.last_mut().unwrap(), "alice-4").await;
    assert_eq!(rig.taken_at("alice"), "alice-4");
    let mut owner = rig.connect().await;
    send(&mut owner, food("a:food:1")).await;
    settle().await;
    assert_eq!(rig.posts().len(), 1);
    assert!(started.elapsed() < Duration::from_secs(5));

    sleep(Duration::from_secs(6)).await;
    alices.push(rig.connect_as(ALICE_TOKEN).await);
    snap(alices.last_mut().unwrap(), "alice-5").await;
    assert_eq!(rig.taken_at("alice"), "alice-5");

    // The one before it and three more are being closed.
    assert_eq!(close_unanswered(&mut alices[3]).await, 1000);
    for _ in 0..2 {
        alices.push(rig.connect_as(ALICE_TOKEN).await);
    }
    for _ in 0..20 {
        let mut refused = rig.connect_as(ALICE_TOKEN).await;
        assert_eq!(closed(&mut refused).await, 1013);
    }
    settle().await;
    let mut waiting = Vec::new();
    for _ in 0..16 {
        waiting.push(rig.websocket(PIPE).await);
    }
    assert_eq!(rig.status(None).await, 503);
    assert_eq!(rig.count(REFUSED), 1);
    assert_eq!(rig.count("alice: A mod connected."), 7);
}

const UNKNOWN_ID: &str = "333333333333333333";

/// One request of its own connection: the status, the headers in lower case and the body.
async fn http(
    rig: &Rig,
    method: &str,
    path: &str,
    headers: &str,
    body: &[u8],
) -> (u16, String, String) {
    let stream = rig.open(PIPE).await;
    let head = format!(
        "{method} {path} HTTP/1.1\r\nHost: bridge.test\r\n{headers}Content-Length: {}\r\n\r\n",
        body.len()
    );
    exchange(stream, head, body).await
}

/// Sends a request on a stream and reads until the bridge closes it.
async fn exchange(mut stream: DuplexStream, head: String, body: &[u8]) -> (u16, String, String) {
    stream.write_all(head.as_bytes()).await.unwrap();
    stream.write_all(body).await.unwrap();
    let mut answer = Vec::new();
    let read = stream.read_to_end(&mut answer);
    timeout(WAIT, read).await.expect("not closed").unwrap();
    let answer = String::from_utf8(answer).unwrap();
    let (head, body) = answer.split_once("\r\n\r\n").unwrap();
    let status = head.split(' ').nth(1).unwrap().parse().unwrap();
    (status, head.to_ascii_lowercase(), body.to_owned())
}

/// As Discord sends it.
async fn interaction(rig: &Rig, body: &Value) -> (u16, String, String) {
    let body = body.to_string();
    let headers = format!(
        "X-Signature-Ed25519: {}\r\nX-Signature-Timestamp: {SIGNED_AT}\r\n",
        sign(SIGNED_AT, body.as_bytes())
    );
    http(rig, "POST", "/discord", &headers, body.as_bytes()).await
}

async fn asked(rig: &Rig, user: &str) -> String {
    let (status, head, body) = interaction(rig, &command(user, true)).await;
    assert_eq!(status, 200);
    assert!(head.contains("\r\ncontent-type: application/json"));
    answer_text(&body)
}

#[tokio::test(start_paused = true)]
async fn no_discord_route_without_the_settings() {
    let rig = Rig::new();
    for method in ["GET", "POST", "PUT"] {
        assert_eq!(http(&rig, method, "/discord", "", b"").await.0, 404);
    }
    assert_eq!(interaction(&rig, &json!({ "type": 1 })).await.0, 404);
}

#[tokio::test(start_paused = true)]
async fn the_discord_route() {
    let rig = Rig::with_discord();
    let (status, head, body) = interaction(&rig, &json!({ "type": 1 })).await;
    assert_eq!((status, body.as_str()), (200, r#"{"type":1}"#));
    assert!(head.contains("\r\ncontent-type: application/json"));
    for method in ["GET", "PUT", "DELETE"] {
        assert_eq!(http(&rig, method, "/discord", "", b"").await.0, 405);
    }
    let (status, _, body) = http(&rig, "POST", "/discord", "", &[b'a'; 32 * 1024 + 1]).await;
    assert_eq!((status, body.as_str()), (413, ""));
    // 32 KB is taken, and then its missing signature is seen.
    let (status, _, body) = http(&rig, "POST", "/discord", "", &[b'a'; 32 * 1024]).await;
    assert_eq!((status, body.as_str()), (401, ""));
    assert_eq!(http(&rig, "GET", "/healthz", "", b"").await.0, 200);
    assert_eq!(rig.status(Some("null")).await, 403);
    assert_eq!(rig.status(None).await, 101);
}

#[tokio::test(start_paused = true)]
async fn discord_takes_no_place_and_disturbs_nothing() {
    let rig = Rig::with_discord();
    let mut owner = rig.connect().await;
    send(&mut owner, snapshot_message(marked_snapshot("Owner"))).await;
    send(&mut owner, food("a:food:1")).await;
    settle().await;
    let kept = rig.bridge.snapshot("owner").unwrap().data;
    let posts = rig.posts();

    let mut waiting = Vec::new();
    for _ in 0..16 {
        waiting.push(rig.websocket(PIPE).await);
    }
    assert_eq!(rig.status(None).await, 503);
    for _ in 0..3 {
        assert!(asked(&rig, OWNER_ID).await.contains("OwnerFood"));
    }
    let alice = asked(&rig, ALICE_ID).await;
    assert_eq!(
        alice,
        "Nothing has come from the game since the bridge started."
    );
    asked(&rig, UNKNOWN_ID).await;

    assert_eq!(rig.bridge.snapshot("owner").unwrap().data, kept);
    assert_eq!(rig.posts(), posts);
    assert_eq!(rig.count("The mod's connection ended."), 0);
    send(&mut owner, event(alert("a:bank:2", "bank", "open"))).await;
    settle().await;
    assert_eq!(rig.posts().len(), posts.len() + 1);
}

#[tokio::test(start_paused = true)]
async fn discord_log_lines_come_once_a_minute() {
    const LINES: [&str; 3] = [
        "Answered a status request.",
        "Refused a status request from someone unknown.",
        "Refused a request to /discord with a wrong signature.",
    ];
    let rig = Rig::with_discord();
    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    send(&mut alice, snapshot_message(marked_snapshot("Alice"))).await;
    settle().await;
    let ask = async || {
        for _ in 0..3 {
            asked(&rig, ALICE_ID).await;
            asked(&rig, UNKNOWN_ID).await;
            let body = command(OWNER_ID, false).to_string();
            let headers = format!(
                "X-Signature-Ed25519: {}\r\nX-Signature-Timestamp: {SIGNED_AT}\r\n",
                "0".repeat(128)
            );
            let answer = http(&rig, "POST", "/discord", &headers, body.as_bytes()).await;
            assert_eq!((answer.0, answer.2.as_str()), (401, ""));
        }
    };
    ask().await;
    for line in LINES {
        assert_eq!(rig.count(line), 1);
    }
    sleep(Duration::from_secs(61)).await;
    ask().await;
    for line in LINES {
        assert_eq!(rig.count(line), 2);
    }
}

/// A request to the card's listener.
async fn card_http(rig: &Rig, method: &str, path: &str, headers: &str) -> (u16, String, String) {
    let stream = rig.open_card().await;
    let head = format!("{method} {path} HTTP/1.1\r\nHost: bridge.test\r\n{headers}\r\n");
    exchange(stream, head, b"").await
}

fn bearer(token: &str) -> String {
    format!("Authorization: Bearer {token}\r\n")
}

async fn card(rig: &Rig) -> (u16, String, String) {
    card_http(rig, "GET", "/card", &bearer(CARD_TOKEN)).await
}

/// The card, which must be the embed of `/status` at the same time.
async fn card_as_status(rig: &Rig) -> Value {
    let now = Instant::now();
    let (status, head, body) = card(rig).await;
    assert_eq!(status, 200);
    assert!(head.contains("\r\ncontent-type: application/json"));
    let (status, _, asked) = interaction(rig, &command(OWNER_ID, true)).await;
    assert_eq!(status, 200);
    assert_eq!(now.elapsed(), Duration::ZERO);
    let body: Value = serde_json::from_str(&body).unwrap();
    assert_eq!(body, answer_embed(&asked));
    body
}

#[tokio::test(start_paused = true)]
async fn the_card_is_the_embed_of_status() {
    let rig = Rig::with_discord();
    let (status, _, body) = card(&rig).await;
    assert_eq!((status, body.as_str()), (204, ""));

    let mut owner = rig.connect().await;
    assert_eq!(card(&rig).await.0, 204);
    let mut skill = example("snapshot.json")["data"].clone();
    skill["taken_at"] = json!("skill");
    skill["combat"] = Value::Null;
    skill["action"] = json!({ "skill_id": "MelvorBase:Woodcutting", "target": "Oak Tree" });
    send(&mut owner, snapshot_message(skill)).await;
    settle().await;
    let embed = card_as_status(&rig).await;
    assert_eq!(embed["title"], "\u{1fa93} Woodcutting: Oak Tree");

    send(&mut owner, example("snapshot.json")).await;
    settle().await;
    let embed = card_as_status(&rig).await;
    assert!(embed["title"].as_str().unwrap().contains("Fighting"));

    stay(&mut owner, 45).await;
    let embed = card_as_status(&rig).await;
    let text = embed["description"].as_str().unwrap();
    assert!(text.starts_with("No news from the game"), "{text}");

    drop(owner);
    sleep(Duration::from_secs(200)).await;
    let embed = card_as_status(&rig).await;
    assert_eq!(embed["title"], "\u{1f4a4} The game is closed");
}

#[tokio::test(start_paused = true)]
async fn the_card_shows_the_owner_and_nobody_else() {
    let rig = Rig::with(&ALICE);
    let mut owner = rig.connect().await;
    send(&mut owner, snapshot_message(marked_snapshot("Owner"))).await;
    settle().await;
    let (status, _, before) = card(&rig).await;
    assert_eq!(status, 200);
    for marker in markers("Owner") {
        assert!(before.contains(&marker), "{marker}: {before}");
    }

    let mut alice = rig.connect_as(ALICE_TOKEN).await;
    send(&mut alice, snapshot_message(marked_snapshot("Alice"))).await;
    settle().await;
    let named = format!("{}X-Player: alice\r\n", bearer(CARD_TOKEN));
    for (path, headers) in [
        ("/card", bearer(CARD_TOKEN)),
        ("/card?player=alice", bearer(CARD_TOKEN)),
        ("/card", named),
    ] {
        let (status, _, after) = card_http(&rig, "GET", path, &headers).await;
        assert_eq!((status, &after), (200, &before));
        for marker in markers("Alice") {
            assert!(!after.contains(&marker), "{marker}");
        }
    }

    // No refusal carries any of it.
    let right = bearer(CARD_TOKEN);
    let origin = format!("{right}Origin: http://example.com\r\n");
    for (method, headers, refused) in [
        ("GET", bearer(ALICE_TOKEN), 401),
        ("GET", bearer(MOD_TOKEN), 401),
        ("GET", String::new(), 401),
        ("GET", right.repeat(2), 401),
        ("GET", origin, 403),
        ("POST", right.clone(), 405),
        ("HEAD", right.clone(), 405),
        ("PUT", right.clone(), 405),
    ] {
        let (status, head, body) = card_http(&rig, method, "/card", &headers).await;
        assert_eq!((status, body.as_str()), (refused, ""), "{method} {headers}");
        assert_eq!(head.contains("\r\nallow: get"), refused == 405);
    }
}

#[tokio::test(start_paused = true)]
async fn the_routes_of_the_two_listeners() {
    let right = bearer(CARD_TOKEN);
    for rig in [Rig::with_discord(), Rig::without_card()] {
        for headers in ["", right.as_str()] {
            for method in ["GET", "POST"] {
                assert_eq!(http(&rig, method, "/card", headers, b"").await.0, 404);
            }
        }
    }

    let rig = Rig::with_discord();
    let upgrade = "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\n\
                   Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n";
    for (method, path, headers) in [
        ("GET", "/", ""),
        ("GET", "/", upgrade),
        ("GET", "/healthz", ""),
        ("POST", "/discord", ""),
        ("GET", "/card/x", right.as_str()),
    ] {
        let status = card_http(&rig, method, path, headers).await.0;
        assert_eq!(status, 404, "{method} {path}");
    }
}

#[tokio::test(start_paused = true)]
async fn without_the_cards_token_there_is_no_card() {
    let rig = Rig::without_card();
    let mut owner = rig.connect().await;
    send(&mut owner, snapshot_message(marked_snapshot("Owner"))).await;
    settle().await;
    for headers in [
        String::new(),
        bearer(CARD_TOKEN),
        bearer(MOD_TOKEN),
        bearer(""),
    ] {
        let (status, _, body) = card_http(&rig, "GET", "/card", &headers).await;
        assert_eq!((status, body.as_str()), (404, ""), "{headers}");
    }
}

#[tokio::test(start_paused = true)]
async fn the_cards_limits_on_a_request() {
    let rig = Rig::new();
    let long = format!(
        "{}X-Long: {}\r\n",
        bearer(CARD_TOKEN),
        "a".repeat(17 * 1024)
    );
    assert_eq!(card_http(&rig, "GET", "/card", &long).await.0, 431);

    // A body that is announced and never sent is not waited for.
    let started = Instant::now();
    let headers = format!("{}Content-Length: 1000\r\n", bearer(CARD_TOKEN));
    let (status, head, _) = card_http(&rig, "GET", "/card", &headers).await;
    assert_eq!(status, 204);
    assert!(head.contains("connection: close"));
    assert_eq!(started.elapsed(), Duration::ZERO);
}

#[tokio::test(start_paused = true)]
async fn a_wrong_token_for_the_card_is_logged_once_a_minute() {
    const LINE: &str = "A request for the card had a wrong token.";
    let rig = Rig::new();
    let ask = async || {
        for _ in 0..3 {
            let answer = card_http(&rig, "GET", "/card", &bearer(WRONG_TOKEN)).await;
            assert_eq!(answer.0, 401);
        }
    };
    ask().await;
    assert_eq!(rig.count(LINE), 1);
    sleep(Duration::from_secs(61)).await;
    ask().await;
    assert_eq!(rig.count(LINE), 2);
    let lines = rig.lines.lock().unwrap().len();
    assert_eq!(card(&rig).await.0, 204);
    assert_eq!(rig.lines.lock().unwrap().len(), lines);
}

/// Connections that send half a request.
async fn slow_cards(rig: &Rig) -> Vec<DuplexStream> {
    let mut slow = Vec::new();
    for _ in 0..4 {
        let mut stream = rig.open_card().await;
        stream.write_all(b"GET /card HTTP/1.1\r\n").await.unwrap();
        slow.push(stream);
    }
    slow
}

#[tokio::test(start_paused = true)]
async fn five_slow_cards_hold_up_neither_the_mod_nor_status() {
    let rig = Rig::with_discord();
    let _slow = slow_cards(&rig).await;
    let started = Instant::now();
    let fifth = async {
        assert_eq!(card(&rig).await.0, 200);
        assert_eq!(started.elapsed().as_secs(), 10);
    };
    let others = async {
        let mut owner = rig.connect().await;
        send(&mut owner, snapshot_message(marked_snapshot("Owner"))).await;
        settle().await;
        assert!(asked(&rig, OWNER_ID).await.contains("OwnerFood"));
        assert!(started.elapsed() < Duration::from_secs(1));
        owner
    };
    let ((), _owner) = tokio::join!(fifth, others);
}

#[tokio::test(start_paused = true)]
async fn the_card_and_the_first_listener_take_no_places_of_each_other() {
    let rig = Rig::new();
    let started = Instant::now();
    let slow = slow_cards(&rig).await;
    let mut first = Vec::new();
    for _ in 0..64 {
        first.push(rig.open(PIPE).await);
    }
    assert_eq!(started.elapsed(), Duration::ZERO);
    drop((slow, first));

    let rig = Rig::new();
    let mut owner = rig.connect().await;
    send(&mut owner, snapshot_message(marked_snapshot("Owner"))).await;
    settle().await;
    let mut waiting = Vec::new();
    for _ in 0..16 {
        waiting.push(rig.websocket(PIPE).await);
    }
    let mut slow = Vec::new();
    for _ in 0..64 {
        let mut stream = rig.open(PIPE).await;
        stream.write_all(b"GET / HTTP/1.1\r\n").await.unwrap();
        slow.push(stream);
    }
    let started = Instant::now();
    assert_eq!(card(&rig).await.0, 200);
    assert_eq!(started.elapsed(), Duration::ZERO);
}
