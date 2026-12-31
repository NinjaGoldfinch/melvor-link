//! Discord's requests to `/discord`, as plain code: from the settings, the headers, the raw body, the
//! players' states and the time to a status and a body. It changes nothing and keeps nothing.
//!
//! Anyone on the internet can send one. Nothing of the body is parsed before the signature fits, and nothing
//! of it is logged: it holds a secret of Discord's and the user's id and name.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use crate::players::{Players, Roster};
use crate::settings::Discord;
use crate::status::{self, Embed};
use axum::http::{HeaderMap, HeaderValue, StatusCode};
use ed25519_dalek::Signature;
use serde::Deserialize;
use serde_json::json;
use std::time::Duration;

pub const MAX_BODY: usize = 32 * 1024;
pub const SIGNATURE: &str = "x-signature-ed25519";
pub const TIMESTAMP: &str = "x-signature-timestamp";
/// What a user who is no player is told.
pub const NOT_SET_UP: &str = "You are not set up to use this command.";

pub const ANSWERED: &str = "Answered a status request.";
pub const UNKNOWN_USER: &str = "Refused a status request from someone unknown.";
pub const WRONG_SIGNATURE: &str = "Refused a request to /discord with a wrong signature.";

const PING: u64 = 1;
const COMMAND: u64 = 2;
/// The message flag that shows an answer to nobody but the one who asked.
const ONLY_THE_ASKER: u64 = 64;

pub struct Answer {
    pub status: StatusCode,
    /// JSON. None for an empty body.
    pub body: Option<String>,
    /// For the log.
    pub line: Option<&'static str>,
}

#[derive(Deserialize)]
struct Interaction {
    #[serde(rename = "type")]
    kind: u64,
}

/// Who typed a command: `member.user` in a server, `user` in a direct message.
#[derive(Deserialize)]
struct Asker {
    member: Option<Member>,
    user: Option<User>,
}

#[derive(Deserialize)]
struct Member {
    user: Option<User>,
}

#[derive(Deserialize)]
struct User {
    id: String,
}

pub fn answer(
    discord: &Discord,
    headers: &HeaderMap,
    body: &[u8],
    roster: &Roster,
    players: &Players,
    now: Duration,
) -> Answer {
    if !signed(discord, headers, body) {
        return Answer {
            status: StatusCode::UNAUTHORIZED,
            body: None,
            line: Some(WRONG_SIGNATURE),
        };
    }
    match serde_json::from_slice::<Interaction>(body) {
        Ok(Interaction { kind: PING }) => Answer {
            status: StatusCode::OK,
            body: Some(json!({ "type": PING }).to_string()),
            line: None,
        },
        Ok(Interaction { kind: COMMAND }) => command(discord, body, roster, players, now),
        _ => bad_request(),
    }
}

fn signed(discord: &Discord, headers: &HeaderMap, body: &[u8]) -> bool {
    let (Some(signature), Some(timestamp)) = (only(headers, SIGNATURE), only(headers, TIMESTAMP))
    else {
        return false;
    };
    let timestamp = timestamp.as_bytes();
    if timestamp.is_empty() || !timestamp.iter().all(u8::is_ascii_graphic) {
        return false;
    }
    let Some(signature) = hex::<64>(signature.as_bytes()) else {
        return false;
    };
    let message = [timestamp, body].concat();
    discord
        .public_key
        .verify_strict(&message, &Signature::from_bytes(&signature))
        .is_ok()
}

/// The header's value, when it is given exactly once.
pub(crate) fn only<'a>(headers: &'a HeaderMap, name: &str) -> Option<&'a HeaderValue> {
    let mut all = headers.get_all(name).iter();
    match (all.next(), all.next()) {
        (Some(value), None) => Some(value),
        _ => None,
    }
}

/// Only who asks is read, never the command's name or its options.
fn command(
    discord: &Discord,
    body: &[u8],
    roster: &Roster,
    players: &Players,
    now: Duration,
) -> Answer {
    let Ok(asker) = serde_json::from_slice::<Asker>(body) else {
        return bad_request();
    };
    let user = match asker.member {
        Some(member) => member.user,
        None => asker.user,
    };
    let Some(id) = user.and_then(|user| user_id(&user.id)) else {
        return bad_request();
    };
    let player = discord
        .users
        .iter()
        .find(|(user, _)| *user == id)
        .and_then(|(_, name)| roster.by_name(name));
    let Some(player) = player else {
        let embed = Embed {
            description: Some(NOT_SET_UP.to_owned()),
            ..Embed::default()
        };
        return reply(embed, UNKNOWN_USER);
    };
    let newest = players.snapshot(player);
    let connected = players.is_connected(player);
    let embed = status::embed(newest.as_ref(), connected, players.started(), now);
    reply(embed, ANSWERED)
}

/// Every answer to a command is made here: only the one who typed it sees it, and it mentions nobody.
fn reply(embed: Embed, line: &'static str) -> Answer {
    let body = json!({
        "type": 4,
        "data": {
            "flags": ONLY_THE_ASKER,
            "allowed_mentions": { "parse": [] },
            "embeds": [embed],
        },
    });
    Answer {
        status: StatusCode::OK,
        body: Some(body.to_string()),
        line: Some(line),
    }
}

fn bad_request() -> Answer {
    Answer {
        status: StatusCode::BAD_REQUEST,
        body: None,
        line: None,
    }
}

/// A Discord user id: 1 to 20 digits, a number above 0 that fits 64 bits, with no leading zero.
pub(crate) fn user_id(text: &str) -> Option<u64> {
    // Digits first: `parse` would take `+1`.
    let shaped =
        text.len() <= 20 && !text.starts_with('0') && text.bytes().all(|b| b.is_ascii_digit());
    shaped.then(|| text.parse().ok()).flatten()
}

/// Exactly `N` bytes, written as twice as many hex characters.
pub(crate) fn hex<const N: usize>(text: &[u8]) -> Option<[u8; N]> {
    if text.len() != N.saturating_mul(2) {
        return None;
    }
    let digit = |b: u8| u8::try_from(char::from(b).to_digit(16)?).ok();
    let mut bytes = [0; N];
    let (pairs, _) = text.as_chunks::<2>();
    for (byte, &[high, low]) in bytes.iter_mut().zip(pairs) {
        *byte = digit(high)?.checked_mul(16)?.checked_add(digit(low)?)?;
    }
    Some(bytes)
}
