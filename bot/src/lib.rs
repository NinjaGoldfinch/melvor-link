//! A Discord bot that keeps one message in one channel equal to the bridge's card (`GET /card`). It is a
//! client of Discord's HTTP API only.
//!
//! The decisions ([`card`], [`keeper`]) are plain code that takes the time as a value. [`store`], [`bridge`],
//! [`discord`], [`run`] and `main.rs` are the thin parts around them.

pub mod bridge;
pub mod card;
pub mod discord;
pub mod http;
pub mod keeper;
pub mod log;
pub mod run;
pub mod settings;
pub mod store;

pub const VERSION: &str = env!("CARGO_PKG_VERSION");

/// A channel's or a message's id: 1 to 20 digits, a number above 0 that fits 64 bits, with no leading zero.
/// Only such a text ever gets into a path or the state file.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Id(u64);

impl Id {
    pub fn parse(text: &str) -> Option<Id> {
        let digits = !text.is_empty()
            && text.len() <= 20
            && !text.starts_with('0')
            && text.bytes().all(|b| b.is_ascii_digit());
        if !digits {
            return None;
        }
        text.parse().ok().map(Id)
    }
}

impl std::fmt::Display for Id {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}", self.0)
    }
}
