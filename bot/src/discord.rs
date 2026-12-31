//! The client for Discord's HTTP API. The host and the path are fixed here. It looks up no name and connects
//! nowhere until there is a request to send, and only `main.rs` builds it with the real host: tests must not
//! reach Discord, and a sandbox without network would hide a call that does.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use crate::http::exchange;
use crate::keeper::{Answer, Request};
use crate::settings::BotToken;
use crate::{Id, VERSION};
use axum::body::Body;
use axum::http::{HeaderValue, Method, header};
use serde_json::json;
use std::future::Future;
use std::io;
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpStream;
use tokio::time::{Instant, timeout_at};
use tokio_rustls::TlsConnector;
use tokio_rustls::client::TlsStream;
use tokio_rustls::rustls::pki_types::ServerName;
use tokio_rustls::rustls::{ClientConfig, RootCertStore, crypto};

/// The name that is connected to and that the certificate must be for.
pub const HOST: &str = "discord.com";
const PATH: &str = "/api/v10";
/// For each request, connecting included.
pub const LIMIT: Duration = Duration::from_secs(10);
/// The most bytes of an answer's body that are read.
pub const MAX_ANSWER: usize = 64 * 1024;
const NONCE_BYTES: usize = 12;

pub trait Discord: Send + Sync + 'static {
    /// Sends one request, once.
    fn send(&self, request: &Request) -> impl Future<Output = Answer> + Send;
}

/// `ring`'s, as the crates were chosen. It is marked deprecated only for having no post-quantum key exchange,
/// which the `aws-lc-rs` provider has.
#[allow(deprecated)]
fn provider() -> crypto::CryptoProvider {
    crypto::ring::default_provider()
}

/// 24 lower-case hex characters from the TLS provider's secure random. None when it fails.
pub fn nonce() -> Option<String> {
    let mut bytes = [0; NONCE_BYTES];
    provider().secure_random.fill(&mut bytes).ok()?;
    Some(bytes.iter().map(|byte| format!("{byte:02x}")).collect())
}

/// The roots of the `webpki-roots` crate, and nothing else.
pub fn roots() -> RootCertStore {
    webpki_roots::TLS_SERVER_ROOTS.iter().cloned().collect()
}

/// The normal certificate checks against these roots.
pub fn client_config(roots: RootCertStore) -> Option<Arc<ClientConfig>> {
    let mut config = ClientConfig::builder_with_provider(Arc::new(provider()))
        .with_safe_default_protocol_versions()
        .ok()?
        .with_root_certificates(roots)
        .with_no_client_auth();
    config.alpn_protocols = vec![b"http/1.1".to_vec()];
    Some(Arc::new(config))
}

pub struct HttpDiscord {
    /// None for [`HOST`] itself. A test gives an address of its own; the name stays.
    address: Option<SocketAddr>,
    tls: TlsConnector,
    channel: Id,
    token: BotToken,
}

impl HttpDiscord {
    pub fn new(
        address: Option<SocketAddr>,
        config: Arc<ClientConfig>,
        channel: Id,
        token: BotToken,
    ) -> HttpDiscord {
        HttpDiscord {
            address,
            tls: TlsConnector::from(config),
            channel,
            token,
        }
    }

    /// The connection and the TLS handshake. Nothing of a request is in them.
    pub async fn connect(&self) -> io::Result<TlsStream<TcpStream>> {
        let stream = match self.address {
            Some(address) => TcpStream::connect(address).await?,
            None => TcpStream::connect((HOST, 443)).await?,
        };
        let name = ServerName::try_from(HOST).map_err(io::Error::other)?;
        self.tls.connect(name, stream).await
    }
}

impl Discord for HttpDiscord {
    async fn send(&self, request: &Request) -> Answer {
        through(self.connect(), self.channel, &self.token, request).await
    }
}

/// Connects and sends, both within [`LIMIT`]. Without a connection nothing was sent.
pub async fn through<S>(
    connect: impl Future<Output = io::Result<S>>,
    channel: Id,
    token: &BotToken,
    request: &Request,
) -> Answer
where
    S: AsyncRead + AsyncWrite + Unpin + Send,
{
    let deadline = Instant::now()
        .checked_add(LIMIT)
        .unwrap_or_else(Instant::now);
    let Ok(Ok(stream)) = timeout_at(deadline, connect).await else {
        return Answer::NotSent;
    };
    timeout_at(deadline, over(stream, channel, token, request))
        .await
        .unwrap_or(Answer::Lost)
}

/// The request over a stream that is already connected.
pub async fn over<S>(stream: S, channel: Id, token: &BotToken, request: &Request) -> Answer
where
    S: AsyncRead + AsyncWrite + Unpin + Send,
{
    // It cannot fail for these parts. As a request that never left.
    let Some(request) = build(channel, token, request) else {
        return Answer::NotSent;
    };
    match exchange(stream, request, MAX_ANSWER).await {
        Some(reply) => Answer::Status {
            status: reply.status,
            retry_after: reply.retry_after,
            body: reply.body,
        },
        None => Answer::Lost,
    }
}

fn build(channel: Id, token: &BotToken, request: &Request) -> Option<axum::http::Request<Body>> {
    let (method, path, card) = match request {
        Request::Make { card, .. } => (
            Method::POST,
            format!("{PATH}/channels/{channel}/messages"),
            card,
        ),
        Request::Edit { message, card } => (
            Method::PATCH,
            format!("{PATH}/channels/{channel}/messages/{message}"),
            card,
        ),
    };
    let mut body = json!({ "embeds": [card.embed()], "allowed_mentions": { "parse": [] } });
    if let (Request::Make { nonce, .. }, Some(map)) = (request, body.as_object_mut()) {
        map.insert("nonce".to_owned(), json!(nonce));
        map.insert("enforce_nonce".to_owned(), json!(true));
    }
    let body = body.to_string();
    let agent = format!("DiscordBot (https://github.com/NinjaGoldfinch/melvor-link, {VERSION})");
    axum::http::Request::builder()
        .method(method)
        .uri(path)
        .header(header::HOST, HeaderValue::from_static(HOST))
        .header(header::AUTHORIZATION, token.header())
        .header(header::USER_AGENT, agent)
        .header(header::CONTENT_TYPE, "application/json")
        .header(header::CONTENT_LENGTH, body.len())
        .body(Body::from(body))
        .ok()
}
