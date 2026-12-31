//! `GET /card`, as plain code: from the token, the method, the headers, the players' states and the time to a
//! status and a body. It gives the owner's `/status` embed to a program on the same server, and it changes
//! nothing and keeps nothing.
//!
//! Only the second listener has the route, on loopback: it must never be reached from the internet.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use crate::Token;
use crate::discord::{Answer, only};
use crate::players::{Players, Roster};
use crate::settings::OWNER;
use crate::status;
use axum::http::{HeaderMap, Method, StatusCode, header};
use serde_json::json;
use std::time::Duration;

pub const WRONG_TOKEN: &str = "A request for the card had a wrong token.";

/// The player is always the owner: nothing of the request chooses one.
pub fn answer(
    token: &Token,
    method: &Method,
    headers: &HeaderMap,
    roster: &Roster,
    players: &Players,
    now: Duration,
) -> Answer {
    // A browser's request.
    if headers.contains_key(header::ORIGIN) {
        return empty(StatusCode::FORBIDDEN, None);
    }
    if method != Method::GET {
        return empty(StatusCode::METHOD_NOT_ALLOWED, None);
    }
    let given = only(headers, header::AUTHORIZATION.as_str())
        .and_then(|value| value.to_str().ok())
        .and_then(|value| value.strip_prefix("Bearer "));
    if !given.is_some_and(|given| token.matches(&Token::new(given))) {
        return empty(StatusCode::UNAUTHORIZED, Some(WRONG_TOKEN));
    }
    // The owner is always in the roster.
    let newest = roster
        .by_name(OWNER)
        .and_then(|owner| Some((players.snapshot(owner)?, players.is_connected(owner))));
    // Nothing since the start: the program leaves its card as it is.
    let Some((newest, connected)) = newest else {
        return empty(StatusCode::NO_CONTENT, None);
    };
    let embed = status::embed(Some(&newest), connected, players.started(), now);
    Answer {
        status: StatusCode::OK,
        body: Some(json!(embed).to_string()),
        line: None,
    }
}

fn empty(status: StatusCode, line: Option<&'static str>) -> Answer {
    Answer {
        status,
        body: None,
        line,
    }
}
