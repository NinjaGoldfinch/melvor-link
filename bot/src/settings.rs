//! The settings, from the environment only. An error names the variable and never its value.

use crate::Id;
use axum::http::{HeaderValue, Uri};
use std::ffi::OsString;
use std::fmt;
use std::net::{IpAddr, Ipv6Addr, SocketAddr};
use std::path::PathBuf;

pub const DISCORD_TOKEN: &str = "MELVOR_BOT_DISCORD_TOKEN";
pub const CHANNEL: &str = "MELVOR_BOT_CHANNEL";
pub const CARD_URL: &str = "MELVOR_BOT_CARD_URL";
pub const CARD_TOKEN: &str = "MELVOR_BOT_CARD_TOKEN";
pub const LISTEN: &str = "MELVOR_BOT_LISTEN";
pub const STATE_DIRECTORY: &str = "STATE_DIRECTORY";

#[derive(Debug)]
pub struct Settings {
    pub bot: BotToken,
    pub channel: Id,
    pub card: CardTarget,
    pub listen: SocketAddr,
    pub state: PathBuf,
}

/// The `Authorization` header for Discord. It goes there and nowhere else: the header for the bridge is
/// another field of another type.
#[derive(Clone)]
pub struct BotToken(HeaderValue);

impl BotToken {
    pub fn header(&self) -> HeaderValue {
        self.0.clone()
    }
}

impl fmt::Debug for BotToken {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("BotToken(hidden)")
    }
}

/// Where and how to ask the bridge, built once.
#[derive(Debug, Clone)]
pub struct CardTarget {
    pub address: SocketAddr,
    pub path: Uri,
    pub host: HeaderValue,
    /// Marked sensitive, so `Debug` does not show it.
    pub authorization: HeaderValue,
}

#[derive(Debug)]
pub struct SettingsError {
    pub variable: &'static str,
    pub reason: &'static str,
}

impl fmt::Display for SettingsError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{} {}", self.variable, self.reason)
    }
}

type Result<T> = std::result::Result<T, SettingsError>;

fn wrong<T>(variable: &'static str, reason: &'static str) -> Result<T> {
    Err(SettingsError { variable, reason })
}

impl Settings {
    pub fn read(lookup: impl Fn(&str) -> Option<OsString>) -> Result<Settings> {
        let optional = |name: &'static str| match lookup(name) {
            None => Ok(None),
            Some(value) => match value.into_string() {
                Ok(text) if text.is_empty() => wrong(name, "is empty"),
                Ok(text) => Ok(Some(text)),
                Err(_) => wrong(name, "is not readable text"),
            },
        };
        let required = |name: &'static str| match optional(name)? {
            Some(text) => Ok(text),
            None => wrong(name, "is missing"),
        };

        let discord_token = token(DISCORD_TOKEN, required(DISCORD_TOKEN)?)?;
        let Some(channel) = Id::parse(&required(CHANNEL)?) else {
            return wrong(CHANNEL, "must be a Discord channel id");
        };
        let url = required(CARD_URL)?;
        let card_token = token(CARD_TOKEN, required(CARD_TOKEN)?)?;
        if card_token == discord_token {
            return wrong(
                CARD_TOKEN,
                "must not be the same as MELVOR_BOT_DISCORD_TOKEN",
            );
        }
        let card = target(&url, &card_token)?;
        let listen = match optional(LISTEN)? {
            None => SocketAddr::from(([127, 0, 0, 1], 8792)),
            Some(text) => match text.parse::<SocketAddr>() {
                Ok(address) if address.ip().is_loopback() => address,
                Ok(_) => return wrong(LISTEN, "must be a loopback address"),
                Err(_) => return wrong(LISTEN, "must be an IP address and a port"),
            },
        };
        let state = required(STATE_DIRECTORY)?;
        // systemd puts `:` between the paths when there are several.
        if !state.starts_with('/') || state.contains(':') {
            return wrong(STATE_DIRECTORY, "must be one absolute path");
        }
        let Ok(mut authorization) = HeaderValue::from_str(&format!("Bot {discord_token}")) else {
            return wrong(DISCORD_TOKEN, "cannot be sent");
        };
        authorization.set_sensitive(true);
        Ok(Settings {
            bot: BotToken(authorization),
            channel,
            card,
            listen,
            state: PathBuf::from(state),
        })
    }
}

/// The bridge's rule for a token.
fn token(name: &'static str, text: String) -> Result<String> {
    if text == "example-token-not-real" {
        return wrong(name, "is the made-up token of the examples");
    }
    if text.len() < 32 {
        return wrong(name, "is under 32 characters");
    }
    if text.len() > 1024 {
        return wrong(name, "is over 1024 characters");
    }
    if !text
        .bytes()
        .all(|b| b.is_ascii_alphanumeric() || b"-._~+/=".contains(&b))
    {
        return wrong(name, "may hold only letters, digits and -._~+/=");
    }
    Ok(text)
}

fn target(url: &str, token: &str) -> Result<CardTarget> {
    const SHAPE: &str = "must be http://, a loopback IP address, a port and a path";
    let Some(rest) = url.strip_prefix("http://") else {
        return wrong(CARD_URL, "must start with http://");
    };
    if rest.contains(['@', '?', '#']) {
        return wrong(CARD_URL, "must have no user name, query or fragment");
    }
    let (authority, path) = match rest.find('/') {
        Some(at) => rest.split_at(at),
        None => (rest, "/"),
    };
    let Some(address) = address(authority) else {
        return wrong(CARD_URL, SHAPE);
    };
    if !address.ip().is_loopback() || address.port() == 0 {
        return wrong(CARD_URL, SHAPE);
    }
    let (Ok(path), Ok(host), Ok(mut authorization)) = (
        path.parse::<Uri>(),
        HeaderValue::from_str(authority),
        HeaderValue::from_str(&format!("Bearer {token}")),
    ) else {
        return wrong(CARD_URL, SHAPE);
    };
    authorization.set_sensitive(true);
    Ok(CardTarget {
        address,
        path,
        host,
        authorization,
    })
}

/// An IP address with or without a port. No name is looked up.
fn address(authority: &str) -> Option<SocketAddr> {
    if let Ok(address) = authority.parse::<SocketAddr>() {
        return Some(address);
    }
    let ip = match authority.strip_prefix('[') {
        Some(v6) => IpAddr::V6(v6.strip_suffix(']')?.parse::<Ipv6Addr>().ok()?),
        None => IpAddr::V4(authority.parse().ok()?),
    };
    Some(SocketAddr::new(ip, 80))
}
