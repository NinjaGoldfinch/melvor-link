//! The requests to Discord and to the bridge, and the TLS checks. In-memory streams where there is no clock to
//! speak of; the TLS tests are on loopback, with the real clock and limits.

mod common;

use common::{BOT_TOKEN, CARD_TOKEN, card, channel, message};
use melvor_bot::VERSION;
use melvor_bot::bridge::{self, CardAnswer, HttpSource, Source};
use melvor_bot::card::Card;
use melvor_bot::discord::{self, Discord, HttpDiscord, client_config, roots};
use melvor_bot::http::Body;
use melvor_bot::keeper::{Answer, Request};
use melvor_bot::settings::Settings;
use melvor_bridge::log::Log;
use melvor_bridge::server::Bridge;
use serde_json::{Value, json};
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt, DuplexStream, duplex};
use tokio::net::TcpListener;
use tokio::task::JoinHandle;
use tokio::time::{Instant, sleep, timeout};
use tokio_rustls::TlsAcceptor;
use tokio_rustls::rustls::pki_types::{CertificateDer, PrivateKeyDer};
use tokio_rustls::rustls::{CertificateError, Error, RootCertStore, ServerConfig, crypto};

const WAIT: Duration = Duration::from_secs(5);

fn settings() -> Settings {
    Settings::read(|name| {
        let value = match name {
            "MELVOR_BOT_DISCORD_TOKEN" => BOT_TOKEN,
            "MELVOR_BOT_CHANNEL" => common::CHANNEL,
            "MELVOR_BOT_CARD_URL" => "http://127.0.0.1:8791/card",
            "MELVOR_BOT_CARD_TOKEN" => CARD_TOKEN,
            "STATE_DIRECTORY" => "/nowhere",
            _ => return None,
        };
        Some(value.into())
    })
    .unwrap()
}

/// Reads one whole request.
async fn request_of(stream: &mut (impl AsyncReadExt + Unpin)) -> Vec<u8> {
    let mut read = Vec::new();
    loop {
        let mut some = [0; 4096];
        let n = stream.read(&mut some).await.unwrap_or(0);
        read.extend_from_slice(&some[..n]);
        let text = String::from_utf8_lossy(&read);
        if let Some((head, body)) = text.split_once("\r\n\r\n") {
            let length = head
                .lines()
                .find_map(|line| line.strip_prefix("content-length: "))
                .map_or(0, |n| n.parse().unwrap());
            if body.len() >= length {
                return read;
            }
        }
        if n == 0 {
            return read;
        }
    }
}

/// The other end of a stream: takes one request, answers and closes.
fn server(mut stream: DuplexStream, answer: Vec<u8>) -> JoinHandle<String> {
    tokio::spawn(async move {
        let request = request_of(&mut stream).await;
        let _ = stream.write_all(&answer).await;
        let _ = stream.shutdown().await;
        String::from_utf8(request).unwrap()
    })
}

fn http(status: &str, body: &str) -> Vec<u8> {
    format!(
        "HTTP/1.1 {status}\r\nContent-Length: {}\r\n\r\n{body}",
        body.len()
    )
    .into_bytes()
}

async fn send(request: &Request, answer: Vec<u8>) -> (String, Answer) {
    let (near, far) = duplex(1024 * 1024);
    let server = server(far, answer);
    let answer = discord::over(near, channel(), &settings().bot, request).await;
    (server.await.unwrap(), answer)
}

fn make() -> Request {
    Request::Make {
        card: card("Wolf", 5, "t"),
        nonce: "0123456789abcdef01234567".to_owned(),
    }
}

#[tokio::test]
async fn the_requests_to_discord() {
    let (made, _) = send(&make(), http("200 OK", r#"{"id":"5"}"#)).await;
    let edit = Request::Edit {
        message: message(),
        card: card("Wolf", 5, "t"),
    };
    let (edited, _) = send(&edit, http("200 OK", "{}")).await;
    let mut body = json!({
        "embeds": [common::card_json("Wolf", 5, "t")],
        "allowed_mentions": { "parse": [] },
    });
    for (request, first, nonce) in [
        (
            &edited,
            "PATCH /api/v10/channels/111111111111111111/messages/2222222222222222222 HTTP/1.1",
            false,
        ),
        (
            &made,
            "POST /api/v10/channels/111111111111111111/messages HTTP/1.1",
            true,
        ),
    ] {
        if nonce {
            body["nonce"] = json!("0123456789abcdef01234567");
            body["enforce_nonce"] = json!(true);
        }
        let (head, sent) = request.split_once("\r\n\r\n").unwrap();
        assert_eq!(serde_json::from_str::<Value>(sent).unwrap(), body);
        let mut lines: Vec<&str> = head.lines().collect();
        assert_eq!(lines.remove(0), first);
        lines.sort_unstable();
        let mut expected = [
            "host: discord.com".to_owned(),
            format!("authorization: Bot {BOT_TOKEN}"),
            format!(
                "user-agent: DiscordBot (https://github.com/NinjaGoldfinch/melvor-link, {VERSION})"
            ),
            "content-type: application/json".to_owned(),
            format!("content-length: {}", sent.len()),
        ];
        expected.sort_unstable();
        assert_eq!(lines, expected);
        assert!(!request.contains(CARD_TOKEN));
    }
}

#[tokio::test]
async fn a_key_the_check_does_not_know_cannot_reach_discord() {
    assert!(Card::parse(br#"{"title":"a","content":"@everyone"}"#).is_none());
    // Of a key that is there twice, one is kept, and the bytes are not passed on.
    let card = Card::parse(br#"{"title":"@first","title":"second"}"#).unwrap();
    let request = Request::Edit {
        message: message(),
        card,
    };
    let (sent, _) = send(&request, http("200 OK", "{}")).await;
    assert!(
        sent.contains("second") && !sent.contains("@first"),
        "{sent}"
    );
}

#[tokio::test]
async fn answers_of_discords() {
    let redirect =
        b"HTTP/1.1 302 Found\r\nLocation: http://example.invalid/\r\nContent-Length: 0\r\n\r\n";
    let (_, answer) = send(&make(), redirect.to_vec()).await;
    assert!(matches!(answer, Answer::Status { status: 302, .. }));

    let limited = b"HTTP/1.1 429 Too Many\r\nRetry-After: 65\r\nContent-Length: 0\r\n\r\n";
    let (_, answer) = send(&make(), limited.to_vec()).await;
    assert!(matches!(
        answer,
        Answer::Status { status: 429, retry_after: Some(text), .. } if text == "65"
    ));

    let large = "a".repeat(discord::MAX_ANSWER + 1);
    let (_, answer) = send(&make(), http("200 OK", &large)).await;
    assert!(matches!(
        answer,
        Answer::Status {
            body: Body::TooLarge,
            ..
        }
    ));

    let broken = b"HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n{".to_vec();
    let (_, answer) = send(&make(), broken).await;
    assert!(matches!(
        answer,
        Answer::Status {
            body: Body::Broken,
            ..
        }
    ));

    for nothing in [b"".to_vec(), b"nonsense\r\n\r\n".to_vec()] {
        let (_, answer) = send(&make(), nothing).await;
        assert!(matches!(answer, Answer::Lost), "{answer:?}");
    }
}

#[tokio::test]
async fn the_answers_of_the_bridge() {
    let big = format!(r#"{{"title":"{}"}}"#, "a".repeat(17_000));
    for (status, body, expected) in [
        ("204 No Content", "", CardAnswer::Nothing),
        ("401 Unauthorized", "", CardAnswer::Status(401)),
        ("200 OK", &big, CardAnswer::NotACard),
        ("200 OK", "[]", CardAnswer::NotACard),
        ("200 OK", r#"{"title":"a","url":"b"}"#, CardAnswer::NotACard),
        (
            "200 OK",
            r#"{"title":"a"}"#,
            CardAnswer::Card(Card::parse(br#"{"title":"a"}"#).unwrap()),
        ),
    ] {
        let (near, far) = duplex(1024 * 1024);
        let server = server(far, http(status, body));
        assert_eq!(bridge::over(near, &settings().card).await, expected);
        let request = server.await.unwrap();
        assert!(request.starts_with("GET /card HTTP/1.1\r\n"), "{request}");
        assert!(request.contains(&format!("authorization: Bearer {CARD_TOKEN}\r\n")));
        assert!(!request.contains(BOT_TOKEN));
    }
}

/// The real bridge's card route: with another token it refuses, with the right one it has nothing yet.
#[tokio::test]
async fn the_real_bridge() {
    let token = |text: &str| melvor_bridge::Token::new(text);
    for (kept, expected) in [
        (
            "made-up-other-card-token-8888888888888",
            CardAnswer::Status(401),
        ),
        (CARD_TOKEN, CardAnswer::Nothing),
    ] {
        let bridge = Bridge::new(
            token("made-up-mod-token-000000000000000000"),
            Vec::new(),
            None,
            Some(token(kept)),
            Duration::from_secs(300),
            Duration::from_secs(1_798_000_000),
            Log::to(|_| {}),
        );
        let (near, far) = duplex(64 * 1024);
        bridge.serve_card(None, far);
        assert_eq!(bridge::over(near, &settings().card).await, expected);
    }
}

#[tokio::test]
async fn a_dead_bridge() {
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("no loopback");
    let mut target = settings().card;
    target.address = listener.local_addr().unwrap();
    drop(listener);
    let source = HttpSource { target };
    let asked = source.card();
    assert_eq!(timeout(WAIT, asked).await.unwrap(), CardAnswer::NoAnswer);
}

#[tokio::test(start_paused = true)]
async fn a_request_to_discord_has_10_seconds_connecting_included() {
    let bot = settings().bot;
    for after in [0, 6] {
        let (near, far) = duplex(64 * 1024);
        let connect = async {
            sleep(Duration::from_secs(after)).await;
            Ok(near)
        };
        let asked = Instant::now();
        let request = make();
        let sent = discord::through(connect, channel(), &bot, &request);
        let answer = timeout(Duration::from_secs(60), sent).await.unwrap();
        assert!(matches!(answer, Answer::Lost), "{answer:?}");
        assert_eq!(asked.elapsed().as_secs(), 10);
        // Held until here: the server never answers and never closes.
        drop(far);
    }
    let asked = Instant::now();
    let never = std::future::pending::<std::io::Result<DuplexStream>>();
    let request = make();
    let sent = discord::through(never, channel(), &bot, &request);
    let answer = timeout(Duration::from_secs(60), sent).await.unwrap();
    assert!(matches!(answer, Answer::NotSent), "{answer:?}");
    assert_eq!(asked.elapsed().as_secs(), 10);
}

#[tokio::test(start_paused = true)]
async fn a_request_to_the_bridge_has_5_seconds_connecting_included() {
    let target = settings().card;
    for after in [0, 3] {
        let (near, far) = duplex(64 * 1024);
        let connect = async {
            sleep(Duration::from_secs(after)).await;
            Ok(near)
        };
        let asked = Instant::now();
        let answer = timeout(Duration::from_secs(60), bridge::through(connect, &target));
        assert_eq!(answer.await.unwrap(), CardAnswer::NoAnswer);
        assert_eq!(asked.elapsed().as_secs(), 5);
        drop(far);
    }
}

fn fixture(name: &str) -> Vec<u8> {
    let path = format!("{}/tests/fixtures/{name}", env!("CARGO_MANIFEST_DIR"));
    std::fs::read(path).unwrap()
}

/// A TLS server with the certificate of this name, for one connection. Gives what it read of a request.
#[allow(deprecated)]
async fn tls_server(name: &str) -> (SocketAddr, JoinHandle<Vec<u8>>) {
    let certificate = CertificateDer::from(fixture(&format!("{name}.cert.der")));
    let key = PrivateKeyDer::Pkcs8(fixture(&format!("{name}.key.der")).into());
    let provider = Arc::new(crypto::ring::default_provider());
    let config = ServerConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .unwrap()
        .with_no_client_auth()
        .with_single_cert(vec![certificate], key)
        .unwrap();
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("no loopback");
    let address = listener.local_addr().unwrap();
    let server = tokio::spawn(async move {
        let (stream, _) = listener.accept().await.unwrap();
        let acceptor = TlsAcceptor::from(Arc::new(config));
        let Ok(mut stream) = acceptor.accept(stream).await else {
            return Vec::new();
        };
        let request = request_of(&mut stream).await;
        let _ = stream.write_all(&http("200 OK", r#"{"id":"5"}"#)).await;
        let _ = stream.shutdown().await;
        request
    });
    (address, server)
}

fn client(address: SocketAddr, trusted: RootCertStore) -> HttpDiscord {
    let config = client_config(trusted).unwrap();
    HttpDiscord::new(Some(address), config, channel(), settings().bot)
}

fn only_root(name: &str) -> RootCertStore {
    let mut trusted = RootCertStore::empty();
    let certificate = CertificateDer::from(fixture(&format!("{name}.cert.der")));
    trusted.add(certificate).unwrap();
    trusted
}

/// Why the connection was refused, and what the server read.
async fn refused(name: &str, trusted: RootCertStore) -> (CertificateError, Vec<u8>) {
    let (address, server) = tls_server(name).await;
    let connected = timeout(WAIT, client(address, trusted.clone()).connect()).await;
    let error = connected.unwrap().expect_err("it was taken");
    let error = error.get_ref().and_then(|e| e.downcast_ref::<Error>());
    let Some(Error::InvalidCertificate(why)) = error else {
        panic!("another error: {error:?}");
    };
    let read = timeout(WAIT, server).await.unwrap().unwrap();
    // And as a whole request: nothing is sent.
    let (address, server) = tls_server(name).await;
    let answer = timeout(WAIT, client(address, trusted).send(&make())).await;
    assert!(matches!(answer.unwrap(), Answer::NotSent));
    assert!(timeout(WAIT, server).await.unwrap().unwrap().is_empty());
    (why.clone(), read)
}

#[tokio::test]
async fn a_certificate_nobody_signed_is_refused() {
    let (why, read) = refused("discord", roots()).await;
    assert_eq!(why, CertificateError::UnknownIssuer);
    assert!(read.is_empty());
}

#[tokio::test]
async fn a_trusted_certificate_for_discord_is_taken() {
    let (address, server) = tls_server("discord").await;
    let discord = client(address, only_root("discord"));
    let answer = timeout(WAIT, discord.send(&make())).await.unwrap();
    assert!(
        matches!(answer, Answer::Status { status: 200, .. }),
        "{answer:?}"
    );
    let request = timeout(WAIT, server).await.unwrap().unwrap();
    assert!(request.starts_with(b"POST /api/v10/channels/"));
}

#[tokio::test]
async fn a_trusted_certificate_for_another_name_is_refused() {
    let (why, read) = refused("other", only_root("other")).await;
    assert!(
        matches!(
            why,
            CertificateError::NotValidForName | CertificateError::NotValidForNameContext { .. }
        ),
        "{why:?}"
    );
    assert!(read.is_empty());
}

#[test]
fn a_nonce_is_24_hex_characters_and_new_each_time() {
    let (first, second) = (discord::nonce().unwrap(), discord::nonce().unwrap());
    for nonce in [&first, &second] {
        assert_eq!(nonce.len(), 24);
        assert!(nonce.bytes().all(|b| b"0123456789abcdef".contains(&b)));
    }
    assert_ne!(first, second);
}
