//! Asks the bridge for the card, over plain loopback TCP.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use crate::VERSION;
use crate::card::{self, Card};
use crate::http::{Body, exchange};
use crate::log::Fault;
use crate::settings::CardTarget;
use axum::http::{Request, header};
use std::future::Future;
use std::io;
use std::time::Duration;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpStream;
use tokio::time::timeout;

/// For each request, connecting included.
pub const LIMIT: Duration = Duration::from_secs(5);

#[derive(Debug, PartialEq, Eq)]
pub enum CardAnswer {
    Card(Card),
    /// 204: the card stays as it is.
    Nothing,
    NoAnswer,
    Status(u16),
    NotACard,
}

impl CardAnswer {
    /// The line for an answer that is a fault.
    pub fn fault(&self) -> Option<Fault> {
        let (key, line) = match self {
            CardAnswer::Card(_) | CardAnswer::Nothing => return None,
            CardAnswer::NoAnswer => (
                "bridge none".to_owned(),
                "The bridge gave no answer to a request for the card.".to_owned(),
            ),
            CardAnswer::Status(status) => (
                format!("bridge {status}"),
                format!("The bridge answered {status} to a request for the card."),
            ),
            CardAnswer::NotACard => (
                "bridge not a card".to_owned(),
                "The bridge gave something that is not a card.".to_owned(),
            ),
        };
        Some(Fault { key, line })
    }
}

pub trait Source: Send + Sync + 'static {
    fn card(&self) -> impl Future<Output = CardAnswer> + Send;
}

pub struct HttpSource {
    pub target: CardTarget,
}

impl Source for HttpSource {
    async fn card(&self) -> CardAnswer {
        through(TcpStream::connect(self.target.address), &self.target).await
    }
}

/// Connects and asks, both within [`LIMIT`].
pub async fn through<S>(
    connect: impl Future<Output = io::Result<S>>,
    target: &CardTarget,
) -> CardAnswer
where
    S: AsyncRead + AsyncWrite + Unpin + Send,
{
    let asked = async {
        match connect.await {
            Ok(stream) => over(stream, target).await,
            Err(_) => CardAnswer::NoAnswer,
        }
    };
    timeout(LIMIT, asked).await.unwrap_or(CardAnswer::NoAnswer)
}

/// The request over a stream that is already connected.
pub async fn over<S>(stream: S, target: &CardTarget) -> CardAnswer
where
    S: AsyncRead + AsyncWrite + Unpin + Send,
{
    let request = Request::builder()
        .uri(target.path.clone())
        .header(header::HOST, target.host.clone())
        .header(header::AUTHORIZATION, target.authorization.clone())
        .header(header::USER_AGENT, format!("melvor-bot/{VERSION}"))
        .body(axum::body::Body::empty());
    let Ok(request) = request else {
        return CardAnswer::NoAnswer;
    };
    let Some(reply) = exchange(stream, request, card::MAX).await else {
        return CardAnswer::NoAnswer;
    };
    match (reply.status, reply.body) {
        (204, _) => CardAnswer::Nothing,
        (200, Body::Whole(bytes)) => match Card::parse(&bytes) {
            Some(card) => CardAnswer::Card(card),
            None => CardAnswer::NotACard,
        },
        (200, Body::TooLarge) => CardAnswer::NotACard,
        (200, Body::Broken) => CardAnswer::NoAnswer,
        (status, _) => CardAnswer::Status(status),
    }
}
