//! The messages the mod and the bridge exchange. The examples in
//! `contract/examples` are read by the tests of both sides.

use serde::{Deserialize, Serialize};
use serde_json::Value;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "lowercase")]
pub enum Message {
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
