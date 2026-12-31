//! Both listeners on real loopback sockets, on ports the system chooses, and the built program. The clock is
//! the real one: a paused one can jump ahead while a socket is waiting. Every wait has a limit.

mod common;

use common::{
    CARD_TOKEN, MOD_TOKEN, NOTIFY_TOKEN, OWNER_ID, SIGNED_AT, command, example, sign, signing_key,
};
use futures_util::{SinkExt, StreamExt};
use melvor_bridge::Token;
use melvor_bridge::hub::Hub;
use melvor_bridge::log::Log;
use melvor_bridge::queue::Answer;
use melvor_bridge::server::Bridge;
use melvor_bridge::settings::Discord;
use serde_json::json;
use std::io::Read;
use std::net::{Shutdown, SocketAddr};
use std::os::fd::OwnedFd;
use std::process::{Child, Command, Stdio};
use std::sync::mpsc as std_mpsc;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{mpsc, oneshot};
use tokio::task::{JoinHandle, yield_now};
use tokio::time::timeout;
use tokio_tungstenite::tungstenite::Message;
use tokio_tungstenite::{WebSocketStream, client_async};

/// Clearly under the 10 seconds after which a slow connection is cut, so a loop that waits for one fails.
const WAIT: Duration = Duration::from_secs(5);

struct TakingHub;

impl Hub for TakingHub {
    async fn post(&self, _: Vec<u8>) -> Answer {
        Answer::Status {
            status: 202,
            retry_after: None,
        }
    }
}

fn bridge(card: bool) -> (Bridge, mpsc::UnboundedReceiver<String>) {
    let (sender, lines) = mpsc::unbounded_channel();
    let log = Log::to(move |line| {
        let _ = sender.send(line.to_owned());
    });
    let discord = Discord {
        public_key: signing_key().verifying_key(),
        users: vec![(OWNER_ID.parse().unwrap(), "owner".to_owned())],
    };
    let bridge = Bridge::new(
        Token::new(MOD_TOKEN),
        Vec::new(),
        Some(discord),
        card.then(|| Token::new(CARD_TOKEN)),
        Duration::from_secs(300),
        Duration::from_secs(1_798_507_200),
        log,
    );
    (bridge, lines)
}

/// Waits for a line of the log.
async fn logged(lines: &mut mpsc::UnboundedReceiver<String>, wanted: &str) {
    let read = async {
        while let Some(line) = lines.recv().await {
            if line == wanted {
                return;
            }
        }
        panic!("the log ended");
    };
    let found = timeout(WAIT, read).await;
    found.unwrap_or_else(|_| panic!("not logged: {wanted}"));
}

async fn listener() -> (TcpListener, SocketAddr) {
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("no loopback");
    let address = listener.local_addr().unwrap();
    (listener, address)
}

/// A second handle on the listener's socket, with which it can be broken.
fn breakable(listener: TcpListener) -> (TcpListener, std::net::TcpStream) {
    let listener = listener.into_std().unwrap();
    let other = std::net::TcpStream::from(OwnedFd::from(listener.try_clone().unwrap()));
    (TcpListener::from_std(listener).unwrap(), other)
}

struct Running {
    stop: oneshot::Sender<()>,
    run: JoinHandle<Result<(), &'static str>>,
}

fn run(bridge: &Bridge, first: TcpListener, card: Option<TcpListener>) -> Running {
    let (stop, stopped) = oneshot::channel();
    let bridge = bridge.clone();
    let run = tokio::spawn(async move {
        let stop = async {
            let _ = stopped.await;
        };
        bridge.run(first, card, TakingHub, stop).await
    });
    Running { stop, run }
}

async fn ended(run: JoinHandle<Result<(), &'static str>>) {
    let ended = timeout(Duration::from_secs(8), run).await;
    ended.expect("did not stop").unwrap().unwrap();
}

async fn connect(address: SocketAddr) -> std::io::Result<TcpStream> {
    timeout(WAIT, TcpStream::connect(address))
        .await
        .expect("no answer to a connect")
}

/// One request, and the whole answer.
async fn http(address: SocketAddr, request: &str) -> String {
    let exchange = async {
        let mut stream = connect(address).await.unwrap();
        stream.write_all(request.as_bytes()).await.unwrap();
        let mut answer = String::new();
        stream.read_to_string(&mut answer).await.unwrap();
        answer
    };
    timeout(WAIT, exchange).await.expect("no answer")
}

async fn healthz(address: SocketAddr) -> String {
    http(
        address,
        "GET /healthz HTTP/1.1\r\nHost: bridge.test\r\n\r\n",
    )
    .await
}

async fn card(address: SocketAddr) -> String {
    let request = format!(
        "GET /card HTTP/1.1\r\nHost: bridge.test\r\nAuthorization: Bearer {CARD_TOKEN}\r\n\r\n"
    );
    http(address, &request).await
}

async fn status(address: SocketAddr) -> String {
    let body = command(OWNER_ID, true).to_string();
    let request = format!(
        "POST /discord HTTP/1.1\r\nHost: bridge.test\r\nX-Signature-Ed25519: {}\r\n\
         X-Signature-Timestamp: {SIGNED_AT}\r\nContent-Length: {}\r\n\r\n{body}",
        sign(SIGNED_AT, body.as_bytes()),
        body.len()
    );
    http(address, &request).await
}

async fn mod_(
    address: SocketAddr,
    lines: &mut mpsc::UnboundedReceiver<String>,
) -> WebSocketStream<TcpStream> {
    let stream = connect(address).await.unwrap();
    let upgraded = timeout(WAIT, client_async("ws://bridge.test/", stream)).await;
    let mut mod_ = upgraded.expect("no answer").expect("no upgrade").0;
    let mut hello = example("hello.json");
    hello["token"] = json!(MOD_TOKEN);
    let send = mod_.send(Message::text(hello.to_string()));
    timeout(WAIT, send).await.expect("not sent").unwrap();
    logged(lines, "owner: A mod connected.").await;
    mod_
}

#[tokio::test]
async fn slow_cards_and_a_stop() {
    let (bridge, mut lines) = bridge(true);
    let (first, first_at) = listener().await;
    let (second, card_at) = listener().await;
    let Running { stop, run } = run(&bridge, first, Some(second));
    assert!(card(card_at).await.starts_with("HTTP/1.1 204"));

    let mut slow = Vec::new();
    for _ in 0..5 {
        let mut stream = connect(card_at).await.unwrap();
        let half = stream.write_all(b"GET /card HTTP/1.1\r\n");
        timeout(WAIT, half).await.expect("not sent").unwrap();
        slow.push(stream);
    }
    // Lets the bridge take them.
    for _ in 0..10 {
        yield_now().await;
    }
    let mut owner = mod_(first_at, &mut lines).await;
    assert!(status(first_at).await.starts_with("HTTP/1.1 200"));

    stop.send(()).unwrap();
    let close = timeout(WAIT, owner.next()).await.expect("no close");
    match close {
        Some(Ok(Message::Close(Some(frame)))) => assert_eq!(u16::from(frame.code), 1001),
        other => panic!("no close: {other:?}"),
    }
    // The mod has not answered the close, so the bridge is still stopping.
    for address in [first_at, card_at] {
        assert!(connect(address).await.is_err(), "{address} still listens");
    }
    assert!(!run.is_finished());
    // Answers the close and reads to the end.
    let rest = async { while let Some(Ok(_)) = owner.next().await {} };
    timeout(WAIT, rest).await.expect("still open");
    drop(owner);
    ended(run).await;
    drop(slow);
}

#[tokio::test]
async fn without_a_card_listener() {
    let (bridge, _lines) = bridge(false);
    let (first, first_at) = listener().await;
    let Running { stop, run } = run(&bridge, first, None);
    assert!(healthz(first_at).await.starts_with("HTTP/1.1 200"));
    stop.send(()).unwrap();
    ended(run).await;
}

#[tokio::test]
async fn a_card_listener_without_a_token_is_not_served() {
    let (bridge, _lines) = bridge(false);
    let (first, _) = listener().await;
    let (second, _) = listener().await;
    let run = bridge.run(first, Some(second), TakingHub, std::future::pending());
    let ended = timeout(WAIT, run).await.expect("it is running");
    assert!(ended.is_err());
}

#[tokio::test]
async fn a_fault_of_the_cards_listener_leaves_the_first() {
    let (bridge, mut lines) = bridge(true);
    let (first, first_at) = listener().await;
    let (second, card_at) = listener().await;
    let (second, broken) = breakable(second);
    let Running { stop, run } = run(&bridge, first, Some(second));
    assert!(card(card_at).await.starts_with("HTTP/1.1 204"));

    broken.shutdown(Shutdown::Both).unwrap();
    logged(&mut lines, "Could not accept a connection for the card.").await;
    assert!(healthz(first_at).await.starts_with("HTTP/1.1 200"));
    let _owner = mod_(first_at, &mut lines).await;
    drop(_owner);
    stop.send(()).unwrap();
    ended(run).await;
}

#[tokio::test]
async fn a_fault_of_the_first_listener_leaves_the_cards() {
    let (bridge, mut lines) = bridge(true);
    let (first, first_at) = listener().await;
    let (second, card_at) = listener().await;
    let (first, broken) = breakable(first);
    let Running { stop, run } = run(&bridge, first, Some(second));
    assert!(healthz(first_at).await.starts_with("HTTP/1.1 200"));

    broken.shutdown(Shutdown::Both).unwrap();
    logged(&mut lines, "Could not accept a connection.").await;
    assert!(card(card_at).await.starts_with("HTTP/1.1 204"));
    stop.send(()).unwrap();
    ended(run).await;
}

/// Killed and reaped on every path, a panic included.
struct Program(Child);

impl Drop for Program {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

#[test]
fn a_card_address_that_is_taken_fails_the_start() {
    let taken = std::net::TcpListener::bind("127.0.0.1:0").expect("no loopback");
    let child = Command::new(env!("CARGO_BIN_EXE_melvor-bridge"))
        .env_clear()
        .env("MELVOR_BRIDGE_TOKEN", MOD_TOKEN)
        .env("MELVOR_BRIDGE_NOTIFY_TOKEN", NOTIFY_TOKEN)
        .env("MELVOR_BRIDGE_NOTIFY_URL", "http://127.0.0.1:9/v1/events")
        .env("MELVOR_BRIDGE_LISTEN", "127.0.0.1:0")
        .env("MELVOR_BRIDGE_CARD_TOKEN", CARD_TOKEN)
        .env(
            "MELVOR_BRIDGE_CARD_LISTEN",
            taken.local_addr().unwrap().to_string(),
        )
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    let mut program = Program(child);
    let mut stderr = program.0.stderr.take().unwrap();
    let (sender, receiver) = std_mpsc::channel();
    // Ends when the program does, or is killed.
    std::thread::spawn(move || {
        let mut text = String::new();
        let _ = stderr.read_to_string(&mut text);
        let _ = sender.send(text);
    });
    let text = receiver.recv_timeout(WAIT).expect("the program runs on");
    // Its error stream is closed, so it has ended.
    assert!(!program.0.wait().unwrap().success());
    assert!(text.contains("MELVOR_BRIDGE_CARD_LISTEN"), "{text}");
    assert!(!text.contains("started, listening"), "{text}");
    for token in [MOD_TOKEN, NOTIFY_TOKEN, CARD_TOKEN] {
        assert!(!text.contains(token));
    }
    drop(taken);
}
