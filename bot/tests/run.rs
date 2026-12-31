//! The loops with a fake Discord and a fake bridge. The clock is paused, except where there is a socket.

mod common;

use common::{
    BOT_TOKEN, CARD_TOKEN, FakeDiscord, FakeSource, Folder, Lines, Step, answer, card_json,
    channel, limited, message,
};
use melvor_bot::keeper::{Answer, Request};
use melvor_bot::run::{Accept, keep, run, serve};
use melvor_bot::store::{FILE, Store};
use melvor_bot::{Id, VERSION};
use serde_json::json;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt, DuplexStream};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::oneshot;
use tokio::task::JoinHandle;
use tokio::time::{Instant, sleep, timeout};

struct Running {
    stop: oneshot::Sender<()>,
    run: JoinHandle<Result<(), &'static str>>,
}

impl Running {
    async fn stop(self) -> Duration {
        let asked = Instant::now();
        self.stop.send(()).unwrap();
        self.run.await.unwrap().unwrap();
        asked.elapsed()
    }
}

fn start(folder: &Folder, discord: &FakeDiscord, source: &FakeSource, lines: &Lines) -> Running {
    let (store, message) = Store::open(&folder.0, channel()).unwrap();
    let (stop, stopped) = oneshot::channel();
    let (discord, source, log) = (discord.clone(), source.clone(), lines.log());
    let run = tokio::spawn(async move {
        let stop = async {
            let _ = stopped.await;
        };
        keep(discord, source, store, message, log, stop).await
    });
    Running { stop, run }
}

fn kept(folder: &Folder) -> Option<Id> {
    Store::open(&folder.0, channel()).unwrap().1
}

async fn wait(seconds: u64) {
    sleep(Duration::from_secs(seconds)).await;
}

fn wolf() -> serde_json::Value {
    card_json("Wolf", 1, "1")
}

#[tokio::test(start_paused = true)]
async fn one_message_and_a_restart_edits_it() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    let source = FakeSource::new(wolf());
    let running = start(&folder, &discord, &source, &lines);
    wait(3600).await;
    assert_eq!(discord.requests().len(), 1);
    let id = discord.messages()[0].0;
    assert_eq!(kept(&folder), Some(id));
    running.stop().await;

    source.set(card_json("Bear", 1, "1"));
    let running = start(&folder, &discord, &source, &lines);
    wait(60).await;
    let requests = discord.requests();
    assert_eq!(requests.len(), 2);
    assert!(matches!(&requests[1], Request::Edit { message, .. } if *message == id));
    assert_eq!(discord.messages()[0].2["title"], "Bear");
    running.stop().await;
}

#[tokio::test(start_paused = true)]
async fn a_post_whose_answer_was_lost_makes_one_message() {
    for changed in [false, true] {
        let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
        let source = FakeSource::new(wolf());
        discord.then(Step::Lose);
        let running = start(&folder, &discord, &source, &lines);
        wait(1).await;
        if changed {
            source.set(card_json("Wolf", 1, "2"));
        }
        wait(120).await;
        let requests = discord.requests();
        assert_eq!(requests.len(), if changed { 3 } else { 2 });
        let nonces: Vec<_> = requests
            .iter()
            .filter_map(|request| match request {
                Request::Make { nonce, .. } => Some(nonce),
                Request::Edit { .. } => None,
            })
            .collect();
        assert_eq!(nonces.len(), 2);
        assert_eq!(nonces[0], nonces[1]);
        assert_eq!(discord.messages().len(), 1);
        let time = if changed { "2" } else { "1" };
        assert_eq!(discord.messages()[0].2["timestamp"], time);
        assert_eq!(kept(&folder), Some(discord.messages()[0].0));
        running.stop().await;
    }
}

#[tokio::test(start_paused = true)]
async fn an_id_that_cannot_be_kept_is_used_and_tried_again() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    let source = FakeSource::new(wolf());
    let running = start(&folder, &discord, &source, &lines);
    // Before the first request: nothing is renamed onto a folder.
    std::fs::create_dir(folder.0.join(FILE)).unwrap();
    wait(1).await;
    source.set(card_json("Bear", 1, "1"));
    wait(30).await;
    assert_eq!(discord.requests().len(), 2);
    assert_eq!(discord.messages().len(), 1);
    assert_eq!(lines.count("could not be kept"), 1);
    std::fs::remove_dir(folder.0.join(FILE)).unwrap();
    wait(61).await;
    assert_eq!(kept(&folder), Some(discord.messages()[0].0));
    running.stop().await;
}

#[tokio::test(start_paused = true)]
async fn a_bridge_with_no_card_leaves_the_card() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    let source = FakeSource::new(wolf());
    let running = start(&folder, &discord, &source, &lines);
    wait(10).await;
    for status in [204, 0, 401] {
        source.status(status);
        wait(600).await;
    }
    source.set(json!({ "title": "a", "url": "b" }));
    wait(600).await;
    assert_eq!(discord.requests().len(), 1);
    assert_eq!(lines.count("gave no answer to a request for the card"), 1);
    assert_eq!(lines.count("answered 401 to a request for the card"), 1);
    assert_eq!(lines.count("not a card"), 1);
    running.stop().await;
}

#[tokio::test(start_paused = true)]
async fn answers_of_429_stay_few() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    discord.0.lock().unwrap().always = Some(limited(Some("0")));
    let running = start(&folder, &discord, &FakeSource::new(wolf()), &lines);
    wait(600).await;
    let count = discord.requests().len();
    assert!((500..=600).contains(&count), "{count}");
    running.stop().await;
}

/// The keeper asks for the new message at once, so only the floor is between the two requests.
#[tokio::test(start_paused = true)]
async fn the_floor_between_requests() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    // A message kept from before, which Discord no longer has.
    let (store, _) = Store::open(&folder.0, channel()).unwrap();
    store.save(message()).unwrap();
    let running = start(&folder, &discord, &FakeSource::new(wolf()), &lines);
    wait(10).await;
    let requests = discord.0.lock().unwrap().requests.clone();
    assert_eq!(requests.len(), 2);
    assert!(matches!(requests[0].1, Request::Edit { .. }));
    assert!(matches!(requests[1].1, Request::Make { .. }));
    let between = requests[1].0 - requests[0].0;
    assert!(between >= Duration::from_secs(1), "{between:?}");
    running.stop().await;
}

#[tokio::test(start_paused = true)]
async fn the_bridge_is_asked_every_5_seconds() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    let source = FakeSource::new(wolf());
    let running = start(&folder, &discord, &source, &lines);
    wait(58).await;
    assert_eq!(source.asked(), 12);
    running.stop().await;
}

/// A listener that only fails, as when the process has no file descriptor left.
struct Broken;

impl Accept for Broken {
    type Stream = DuplexStream;

    async fn accept(&self) -> std::io::Result<DuplexStream> {
        Err(std::io::Error::other("broken"))
    }
}

#[tokio::test(start_paused = true)]
async fn a_listener_that_keeps_failing_is_told_of_every_10_minutes() {
    let lines = Lines::default();
    let served = timeout(Duration::from_secs(1199), serve(Broken, lines.log())).await;
    assert!(served.is_err());
    assert_eq!(lines.count("Could not accept a connection."), 2);
}

#[tokio::test(start_paused = true)]
async fn lines_for_one_fault_are_limited_whatever_retry_after_says() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    for seconds in 1..200 {
        discord.then(Step::Answer(limited(Some(&seconds.to_string()))));
    }
    let running = start(&folder, &discord, &FakeSource::new(wolf()), &lines);
    wait(599).await;
    assert!(discord.requests().len() > 10);
    assert_eq!(lines.count("429"), 1, "{:?}", lines.all());
    running.stop().await;
}

#[tokio::test(start_paused = true)]
async fn no_line_holds_a_secret_a_card_or_a_text_of_discords() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    let text = r#"{"message":"MARKER-OF-DISCORD","id":"MARKER-OF-DISCORD"}"#;
    let limited = Answer::Status {
        status: 429,
        retry_after: Some("1336.57".to_owned()),
        body: melvor_bot::http::Body::Whole(text.into()),
    };
    for given in [
        answer(500, text),
        answer(401, text),
        answer(403, text),
        answer(404, text),
        limited,
        answer(400, text),
    ] {
        discord.then(Step::Answer(given));
    }
    discord.then(Step::Answer(Answer::NotSent));
    discord.then(Step::Answer(Answer::Lost));
    discord.then(Step::Answer(answer(200, text)));
    discord.then(Step::Answer(answer(200, text)));
    let source = FakeSource::new(card_json("MARKER-OF-THE-CARD", 1, "1"));
    let running = start(&folder, &discord, &source, &lines);
    // A new card now and then, so that one follows the dropped one.
    for minute in 0..100 {
        source.set(card_json("MARKER-OF-THE-CARD", 1, &minute.to_string()));
        wait(60).await;
    }
    for part in [
        "answered 500",
        "answered 401",
        "answered 403",
        "answered 404",
        "answered 429",
        "answered 400",
        "could not be reached",
        "gave no answer",
        "no usable id",
        "until a restart",
    ] {
        assert!(lines.count(part) >= 1, "{part}: {:?}", lines.all());
    }
    for secret in ["MARKER", BOT_TOKEN, CARD_TOKEN, "1336"] {
        assert_eq!(lines.count(secret), 0, "{secret}: {:?}", lines.all());
    }
    running.stop().await;
}

#[tokio::test(start_paused = true)]
async fn a_stop_waits_for_a_request_under_way_and_keeps_its_id() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    discord.then(Step::Slow(Duration::from_secs(3)));
    let running = start(&folder, &discord, &FakeSource::new(wolf()), &lines);
    wait(1).await;
    assert!(running.stop().await < Duration::from_secs(5));
    assert_eq!(kept(&folder), Some(discord.messages()[0].0));
}

#[tokio::test(start_paused = true)]
async fn a_stop_does_not_wait_for_a_request_that_hangs() {
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    discord.then(Step::Hang);
    let running = start(&folder, &discord, &FakeSource::new(wolf()), &lines);
    wait(1).await;
    assert!(running.stop().await < Duration::from_secs(5));
}

/// With a socket, so the clock is the real one.
#[tokio::test]
async fn healthz_answers_while_discord_and_the_bridge_are_down() {
    let limit = Duration::from_secs(5);
    let (folder, discord, lines) = (Folder::new(), FakeDiscord::default(), Lines::default());
    discord.0.lock().unwrap().always = Some(Answer::NotSent);
    let source = FakeSource::new(wolf());
    source.status(0);
    let (store, message) = Store::open(&folder.0, channel()).unwrap();
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("no loopback");
    let address = listener.local_addr().unwrap();
    let (stop, stopped) = oneshot::channel::<()>();
    let log = lines.log();
    let running = tokio::spawn(async move {
        let stop = async {
            let _ = stopped.await;
        };
        run(listener, discord, source, store, message, log, stop).await
    });
    let asked = async {
        let mut stream = TcpStream::connect(address).await.unwrap();
        let request = b"GET /healthz HTTP/1.1\r\nHost: bot.test\r\n\r\n";
        stream.write_all(request).await.unwrap();
        let mut answer = String::new();
        stream.read_to_string(&mut answer).await.unwrap();
        answer
    };
    let answer = timeout(limit, asked).await.expect("no answer");
    assert!(answer.starts_with("HTTP/1.1 200"), "{answer}");
    let body = format!(r#"{{"ok":true,"version":"{VERSION}"}}"#);
    assert!(answer.ends_with(&body), "{answer}");
    stop.send(()).unwrap();
    timeout(limit, running).await.unwrap().unwrap().unwrap();
    assert!(TcpStream::connect(address).await.is_err());
}
