//! The messages the mod and the bridge exchange. The examples in
//! `contract/examples` are read by the tests of both sides.

use serde::{Deserialize, Serialize};
use serde_json::Value;

/// The mod's secret. Its `Debug` output does not show it.
#[derive(Clone, PartialEq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct Token(pub String);

impl std::fmt::Debug for Token {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Token(hidden)")
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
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
    /// `data` is a ninja-contract v1 event, passed to the hub unchanged.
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
