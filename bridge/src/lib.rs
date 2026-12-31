//! The messages the mod and the bridge exchange. The examples in
//! `contract/examples` are read by the tests of both sides.
//!
//! The decisions ([`card`], [`discord`], [`event`], [`players`], [`queue`], [`state`], [`status`]) are plain
//! code that takes the time as a value. [`server`], [`hub`] and `main.rs` are the thin parts around it.

pub mod card;
pub mod discord;
pub mod event;
pub mod hub;
pub mod log;
pub mod players;
pub mod queue;
pub mod server;
pub mod settings;
pub mod state;
pub mod status;

use serde::{Deserialize, Serialize};
use serde_json::Value;
use subtle::{Choice, ConstantTimeEq};

pub const VERSION: &str = env!("CARGO_PKG_VERSION");

/// A secret. Its `Debug` output does not show it, and it has no `==`: [`Token::matches`] compares in
/// constant time.
///
/// ```
/// let a = melvor_bridge::Token::new("example-token-not-real");
/// let b = a.clone();
/// assert!(a.matches(&b));
/// ```
///
/// ```compile_fail
/// let a = melvor_bridge::Token::new("example-token-not-real");
/// let b = a.clone();
/// assert!(a == b);
/// ```
#[derive(Clone, Serialize, Deserialize)]
#[serde(transparent)]
pub struct Token(String);

impl Token {
    pub fn new(text: impl Into<String>) -> Self {
        Token(text.into())
    }

    /// Compares in constant time. A different length answers early, which is accepted.
    pub fn matches(&self, other: &Token) -> bool {
        self.same(other).into()
    }

    /// As [`Token::matches`], with an answer that can be used without a branch.
    pub(crate) fn same(&self, other: &Token) -> Choice {
        self.0.as_bytes().ct_eq(other.0.as_bytes())
    }

    /// The text of an `Authorization` header.
    pub(crate) fn bearer(&self) -> String {
        format!("Bearer {}", self.0)
    }
}

impl std::fmt::Debug for Token {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Token(hidden)")
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "lowercase")]
pub enum Message {
    /// Always the mod's first message on a connection.
    Hello {
        v: u32,
        id: String,
        session: String,
        sent_at: String,
        token: Token,
    },
    /// `data` is null when no character is open.
    Snapshot {
        v: u32,
        id: String,
        session: String,
        sent_at: String,
        data: Value,
    },
    /// `data` is a ninja-contract v1 event. The bridge builds the hub's event from it (see [`event`]).
    Event {
        v: u32,
        id: String,
        session: String,
        sent_at: String,
        data: Value,
    },
    Request {
        v: u32,
        id: String,
        method: String,
        params: Value,
    },
    Response {
        v: u32,
        id: String,
        reply_to: String,
        ok: bool,
        data: Value,
    },
}
