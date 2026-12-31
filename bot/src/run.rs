//! The program's loops: one asks the bridge, one sends to Discord, and `/healthz` depends on neither.

use crate::bridge::{CardAnswer, Source};
use crate::card::Card;
use crate::discord::{self, Discord};
use crate::keeper::{Keeper, Next};
use crate::log::{FAULT_EVERY, Fault, Log, LogLimit};
use crate::store::Store;
use crate::{Id, VERSION};
use axum::Router;
use axum::http::header;
use axum::response::IntoResponse;
use axum::routing::get;
use hyper_util::rt::TokioIo;
use hyper_util::service::TowerToHyperService;
use std::convert::Infallible;
use std::future::Future;
use std::io;
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{Semaphore, watch};
use tokio::time::{Instant, MissedTickBehavior, sleep, sleep_until, timeout};

/// How often the bridge is asked.
pub const ASK_EVERY: Duration = Duration::from_secs(5);
/// The least time between an answer of Discord's and the next request, whatever the keeper says. Discord
/// blocks an address after many refused requests, and others on this server send from it.
pub const FLOOR: Duration = Duration::from_secs(1);
/// Between two tries to keep a message's id.
const SAVE_EVERY: Duration = Duration::from_secs(60);
/// For a request that is under way when the program stops.
const STOP_LIMIT: Duration = Duration::from_secs(4);
/// Connections to the listener. More wait in the system's queue.
const PLACES: usize = 16;
const HTTP_LIMIT: Duration = Duration::from_secs(10);

/// The program: serves `/healthz` and keeps the card until `stop` is done.
pub async fn run(
    listener: TcpListener,
    discord: impl Discord,
    source: impl Source,
    store: Store,
    message: Option<Id>,
    log: Log,
    stop: impl Future<Output = ()>,
) -> Result<(), &'static str> {
    let served = log.clone();
    // The listener lives in this future, so it refuses new connections as soon as `stop` is done.
    let until = async move {
        tokio::select! {
            _ = stop => {}
            never = serve(listener, served) => match never {},
        }
    };
    keep(discord, source, store, message, log, until).await
}

/// Keeps the card until `stop` is done, without the listener.
pub async fn keep(
    discord: impl Discord,
    source: impl Source,
    store: Store,
    message: Option<Id>,
    log: Log,
    stop: impl Future<Output = ()>,
) -> Result<(), &'static str> {
    let (stopping, stopped) = watch::channel(false);
    let (cards, newest) = watch::channel(None);
    let asker = tokio::spawn(ask(source, cards, log.clone()));
    let mut sender = tokio::spawn(send(discord, newest, store, message, log.clone(), stopped));
    {
        tokio::pin!(stop);
        tokio::select! {
            _ = &mut stop => {}
            _ = &mut sender => return Err("the sender ended"),
        }
    }
    asker.abort();
    stopping.send_replace(true);
    if timeout(STOP_LIMIT, sender).await.is_err() {
        log.line("Stopping with a request to Discord still under way.");
    }
    Ok(())
}

/// Asks the bridge for ever. Only the newest card is kept.
async fn ask(source: impl Source, cards: watch::Sender<Option<Card>>, log: Log) {
    let start = Instant::now();
    let mut faults = LogLimit::new(FAULT_EVERY);
    let mut every = tokio::time::interval(ASK_EVERY);
    every.set_missed_tick_behavior(MissedTickBehavior::Delay);
    loop {
        every.tick().await;
        let answer = source.card().await;
        if let Some(fault) = answer.fault() {
            faults.fault(&log, &fault, start.elapsed());
        }
        if let CardAnswer::Card(card) = answer {
            cards.send_if_modified(|kept| {
                let new = kept.as_ref() != Some(&card);
                if new {
                    *kept = Some(card);
                }
                new
            });
        }
    }
}

/// Sends to Discord, one request at a time, until told to stop.
async fn send(
    discord: impl Discord,
    mut cards: watch::Receiver<Option<Card>>,
    store: Store,
    message: Option<Id>,
    log: Log,
    mut stopping: watch::Receiver<bool>,
) {
    let start = Instant::now();
    let mut keeper = Keeper::new(message);
    let mut faults = LogLimit::new(FAULT_EVERY);
    // When to try again to keep the message's id.
    let mut save_at: Option<Duration> = None;
    let keep = |id: Id, now: Duration, faults: &mut LogLimit| {
        if store.save(id).is_ok() {
            return None;
        }
        let fault = Fault {
            key: "save".to_owned(),
            line: "The message's id could not be kept. Trying again.".to_owned(),
        };
        faults.fault(&log, &fault, now);
        Some(now + SAVE_EVERY)
    };
    while !*stopping.borrow() {
        let now = start.elapsed();
        if save_at.is_some_and(|at| at <= now) {
            save_at = keeper.message().and_then(|id| keep(id, now, &mut faults));
        }
        if let Some(card) = cards.borrow_and_update().clone() {
            keeper.card(card);
        }
        match keeper.next(now, discord::nonce) {
            Next::Wait { until, fault } => {
                if let Some(fault) = fault {
                    faults.fault(&log, &fault, now);
                }
                let until = [until, save_at].into_iter().flatten().min();
                tokio::select! {
                    _ = async {
                        match until {
                            Some(until) => sleep_until(start + until).await,
                            None => std::future::pending().await,
                        }
                    } => {}
                    // It fails only when the asking task is gone, which is while stopping.
                    Ok(()) = cards.changed() => {}
                    _ = stopping.changed() => {}
                }
            }
            Next::Send(request) => {
                let answer = discord.send(&request).await;
                let now = start.elapsed();
                let outcome = keeper.answered(now, &request, answer);
                if let Some(fault) = outcome.fault {
                    faults.fault(&log, &fault, now);
                }
                if let Some(id) = outcome.keep {
                    save_at = keep(id, now, &mut faults);
                }
                tokio::select! {
                    _ = sleep(FLOOR) => {}
                    _ = stopping.changed() => {}
                }
            }
        }
    }
}

/// Where connections come from, so that a test can give one that fails.
pub trait Accept: Send + Sync {
    type Stream: AsyncRead + AsyncWrite + Unpin + Send + 'static;

    fn accept(&self) -> impl Future<Output = io::Result<Self::Stream>> + Send;
}

impl Accept for TcpListener {
    type Stream = TcpStream;

    async fn accept(&self) -> io::Result<TcpStream> {
        TcpListener::accept(self).await.map(|(stream, _)| stream)
    }
}

/// Serves `/healthz` and accepts for ever, with the limits the bridge has.
pub async fn serve(listener: impl Accept, log: Log) -> Infallible {
    let start = Instant::now();
    let mut faults = LogLimit::new(FAULT_EVERY);
    let fault = Fault {
        key: "accept".to_owned(),
        line: "Could not accept a connection.".to_owned(),
    };
    let router = Router::new().route("/healthz", get(healthz));
    let places = Arc::new(Semaphore::new(PLACES));
    loop {
        // It fails only for a closed semaphore, and this one is never closed.
        let admitted = places.clone().acquire_owned().await.ok();
        match listener.accept().await {
            Ok(stream) => {
                let service = TowerToHyperService::new(router.clone());
                tokio::spawn(async move {
                    let connection = hyper::server::conn::http1::Builder::new()
                        .max_buf_size(16384)
                        .keep_alive(false)
                        .serve_connection(TokioIo::new(stream), service);
                    // How it ended is nobody's business.
                    let _ = timeout(HTTP_LIMIT, connection).await;
                    drop(admitted);
                });
            }
            Err(_) => {
                drop(admitted);
                faults.fault(&log, &fault, start.elapsed());
                sleep(Duration::from_secs(1)).await;
            }
        }
    }
}

/// The deploy reads the version from here, to tell the new program from the old one.
async fn healthz() -> impl IntoResponse {
    let body = format!(r#"{{"ok":true,"version":"{VERSION}"}}"#);
    ([(header::CONTENT_TYPE, "application/json")], body)
}
