//! The settings, from the environment only. An error names the variable and never its value.

use crate::Token;
use axum::http::{HeaderValue, Uri};
use std::ffi::OsString;
use std::fmt;
use std::net::{IpAddr, Ipv6Addr, SocketAddr};
use std::time::Duration;

pub const TOKEN: &str = "MELVOR_BRIDGE_TOKEN";
pub const NOTIFY_TOKEN: &str = "MELVOR_BRIDGE_NOTIFY_TOKEN";
pub const NOTIFY_URL: &str = "MELVOR_BRIDGE_NOTIFY_URL";
pub const LISTEN: &str = "MELVOR_BRIDGE_LISTEN";
pub const GONE_SECONDS: &str = "MELVOR_BRIDGE_GONE_SECONDS";

#[derive(Debug)]
pub struct Settings {
    pub token: Token,
    pub notify: NotifyTarget,
    pub listen: SocketAddr,
    pub gone_after: Duration,
}

/// Where and how to post to the hub, built once.
#[derive(Debug, Clone)]
pub struct NotifyTarget {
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

        let token = token(TOKEN, required(TOKEN)?)?;
        let notify_token = self::token(NOTIFY_TOKEN, required(NOTIFY_TOKEN)?)?;
        if token.matches(&notify_token) {
            return wrong(NOTIFY_TOKEN, "must not be the same as MELVOR_BRIDGE_TOKEN");
        }
        let notify = notify(&required(NOTIFY_URL)?, &notify_token)?;

        let listen = match optional(LISTEN)? {
            None => SocketAddr::from(([127, 0, 0, 1], 8790)),
            Some(text) => match text.parse::<SocketAddr>() {
                Ok(address) if address.ip().is_loopback() => address,
                Ok(_) => return wrong(LISTEN, "must be a loopback address"),
                Err(_) => return wrong(LISTEN, "must be an IP address and a port"),
            },
        };

        let gone_after = match optional(GONE_SECONDS)? {
            None => 300,
            Some(text) => match text.parse::<u64>() {
                Ok(seconds) if (120..=86400).contains(&seconds) => seconds,
                _ => return wrong(GONE_SECONDS, "must be a whole number from 120 to 86400"),
            },
        };

        Ok(Settings {
            token,
            notify,
            listen,
            gone_after: Duration::from_secs(gone_after),
        })
    }
}

fn token(name: &'static str, text: String) -> Result<Token> {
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
    Ok(Token::new(text))
}

fn notify(url: &str, token: &Token) -> Result<NotifyTarget> {
    const SHAPE: &str = "must be http://, a loopback IP address, a port and a path";
    let Some(rest) = url.strip_prefix("http://") else {
        return wrong(NOTIFY_URL, "must start with http://");
    };
    if rest.contains(['@', '?', '#']) {
        return wrong(NOTIFY_URL, "must have no user name, query or fragment");
    }
    let (authority, path) = match rest.find('/') {
        Some(at) => rest.split_at(at),
        None => (rest, "/"),
    };
    let Some(address) = address(authority) else {
        return wrong(NOTIFY_URL, SHAPE);
    };
    if !address.ip().is_loopback() || address.port() == 0 {
        return wrong(NOTIFY_URL, SHAPE);
    }
    let (Ok(path), Ok(host), Ok(mut authorization)) = (
        path.parse::<Uri>(),
        HeaderValue::from_str(authority),
        HeaderValue::from_str(&token.bearer()),
    ) else {
        return wrong(NOTIFY_URL, SHAPE);
    };
    authorization.set_sensitive(true);
    Ok(NotifyTarget {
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
