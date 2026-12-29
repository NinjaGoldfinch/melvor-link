mod common;

use common::{MOD_TOKEN, NOTIFY_TOKEN};
use melvor_bridge::hub::{LIMIT, exchange};
use melvor_bridge::queue::Answer;
use melvor_bridge::settings::{NotifyTarget, Settings};
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt, DuplexStream, duplex};
use tokio::time::{Instant, timeout};

fn target() -> NotifyTarget {
    Settings::read(|name| match name {
        "MELVOR_BRIDGE_TOKEN" => Some(MOD_TOKEN.into()),
        "MELVOR_BRIDGE_NOTIFY_TOKEN" => Some(NOTIFY_TOKEN.into()),
        "MELVOR_BRIDGE_NOTIFY_URL" => Some("http://127.0.0.1:8490/v1/events".into()),
        _ => None,
    })
    .unwrap()
    .notify
}

async fn read_request(hub: &mut DuplexStream) -> String {
    let mut request = Vec::new();
    let mut buffer = [0; 1024];
    while !request.ends_with(b"{}") {
        let count = hub.read(&mut buffer).await.unwrap();
        assert!(count > 0);
        request.extend_from_slice(&buffer[..count]);
    }
    String::from_utf8(request).unwrap()
}

/// One attempt against a hub that answers with `reply`.
async fn attempt(reply: &str) -> (Answer, String) {
    let (near, mut far) = duplex(64 * 1024);
    let target = target();
    let answer = exchange(near, &target, b"{}".to_vec());
    let hub = async {
        let request = read_request(&mut far).await;
        far.write_all(reply.as_bytes()).await.unwrap();
        far.shutdown().await.unwrap();
        request
    };
    tokio::join!(answer, hub)
}

#[tokio::test(start_paused = true)]
async fn what_is_sent() {
    let (answer, request) =
        attempt("HTTP/1.1 202 Accepted\r\ncontent-length: 19\r\n\r\n{\"duplicate\": true}").await;
    assert!(matches!(answer, Answer::Status { status: 202, .. }));
    let request = request.to_ascii_lowercase();
    assert!(request.starts_with("post /v1/events http/1.1\r\n"));
    for header in [
        "host: 127.0.0.1:8490".to_owned(),
        format!("authorization: bearer {NOTIFY_TOKEN}"),
        "content-type: application/json".to_owned(),
        format!("user-agent: melvor-bridge/{}", env!("CARGO_PKG_VERSION")),
    ] {
        assert!(request.contains(&format!("\r\n{header}\r\n")), "{header}");
    }
    assert_eq!(request.matches(NOTIFY_TOKEN).count(), 1);
}

#[tokio::test(start_paused = true)]
async fn retry_after_is_read_and_a_redirect_is_not_followed() {
    let (answer, _) =
        attempt("HTTP/1.1 429 Slow\r\nretry-after: 17\r\ncontent-length: 0\r\n\r\n").await;
    assert!(matches!(
        answer,
        Answer::Status {
            status: 429,
            retry_after: Some(17)
        }
    ));
    let (answer, _) =
        attempt("HTTP/1.1 307 Moved\r\nlocation: http://127.0.0.1:1/\r\ncontent-length: 0\r\n\r\n")
            .await;
    assert!(matches!(answer, Answer::Status { status: 307, .. }));
}

#[tokio::test(start_paused = true)]
async fn a_broken_answer_is_no_answer() {
    for reply in ["", "nonsense\r\n\r\n", "HTTP/1.1 2"] {
        assert!(matches!(attempt(reply).await.0, Answer::None), "{reply:?}");
    }
}

#[tokio::test(start_paused = true)]
async fn giving_up_closes_the_stream() {
    let (near, mut far) = duplex(64 * 1024);
    let target = target();
    let started = Instant::now();
    let answer = timeout(LIMIT, exchange(near, &target, b"{}".to_vec()));
    let hub = async {
        read_request(&mut far).await;
        let mut rest = Vec::new();
        timeout(Duration::from_secs(60), far.read_to_end(&mut rest))
            .await
            .expect("the stream stayed open")
            .unwrap();
    };
    let (answer, ()) = tokio::join!(answer, hub);
    assert!(answer.is_err());
    assert_eq!(started.elapsed().as_secs(), 10);
}
