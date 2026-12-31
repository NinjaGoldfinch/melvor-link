//! The settings, from the environment only. An error names the variable and never its value.

use crate::Token;
use crate::discord::{hex, user_id};
use axum::http::{HeaderValue, Uri};
use ed25519_dalek::VerifyingKey;
use std::ffi::OsString;
use std::fmt;
use std::net::{IpAddr, Ipv6Addr, SocketAddr};
use std::time::Duration;

pub const TOKEN: &str = "MELVOR_BRIDGE_TOKEN";
pub const NOTIFY_TOKEN: &str = "MELVOR_BRIDGE_NOTIFY_TOKEN";
pub const NOTIFY_URL: &str = "MELVOR_BRIDGE_NOTIFY_URL";
pub const LISTEN: &str = "MELVOR_BRIDGE_LISTEN";
pub const GONE_SECONDS: &str = "MELVOR_BRIDGE_GONE_SECONDS";
pub const PLAYERS: &str = "MELVOR_BRIDGE_PLAYERS";
pub const DISCORD_PUBLIC_KEY: &str = "MELVOR_BRIDGE_DISCORD_PUBLIC_KEY";
pub const DISCORD_OWNER: &str = "MELVOR_BRIDGE_DISCORD_OWNER";
pub const CARD_TOKEN: &str = "MELVOR_BRIDGE_CARD_TOKEN";
pub const CARD_LISTEN: &str = "MELVOR_BRIDGE_CARD_LISTEN";

/// The name of the owner of `MELVOR_BRIDGE_TOKEN`. [`PLAYERS`] may not list it.
pub const OWNER: &str = "owner";
/// The most names [`PLAYERS`] may hold.
pub const MAX_OTHERS: usize = 15;

#[derive(Debug)]
pub struct Settings {
    /// The owner's.
    pub token: Token,
    /// The other players, in the order of the list.
    pub players: Vec<PlayerToken>,
    pub notify: NotifyTarget,
    pub listen: SocketAddr,
    pub gone_after: Duration,
    /// None when `/discord` is off.
    pub discord: Option<Discord>,
    /// None when the card is off.
    pub card: Option<Card>,
}

/// The second listener, for `GET /card` (see [`crate::card`]).
#[derive(Debug, Clone)]
pub struct Card {
    /// Differs from every other token.
    pub token: Token,
    /// Loopback, and not the first listener's address.
    pub listen: SocketAddr,
}

/// What `/discord` needs. None of it is a secret.
#[derive(Debug, Clone)]
pub struct Discord {
    /// The application's. Never a weak one.
    pub public_key: VerifyingKey,
    /// Each player's Discord user id and name, the owner's under [`OWNER`].
    pub users: Vec<(u64, String)>,
}

/// A player who is not the owner.
#[derive(Debug, Clone)]
pub struct PlayerToken {
    pub name: String,
    pub token: Token,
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
    pub variable: String,
    pub reason: &'static str,
}

impl fmt::Display for SettingsError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{} {}", self.variable, self.reason)
    }
}

type Result<T> = std::result::Result<T, SettingsError>;

fn wrong<T>(variable: &str, reason: &'static str) -> Result<T> {
    Err(SettingsError {
        variable: variable.to_owned(),
        reason,
    })
}

impl Settings {
    pub fn read(lookup: impl Fn(&str) -> Option<OsString>) -> Result<Settings> {
        let optional = |name: &str| match lookup(name) {
            None => Ok(None),
            Some(value) => match value.into_string() {
                Ok(text) if text.is_empty() => wrong(name, "is empty"),
                Ok(text) => Ok(Some(text)),
                Err(_) => wrong(name, "is not readable text"),
            },
        };
        let required = |name: &str| match optional(name)? {
            Some(text) => Ok(text),
            None => wrong(name, "is missing"),
        };

        let token = token(TOKEN, required(TOKEN)?)?;
        let notify_token = self::token(NOTIFY_TOKEN, required(NOTIFY_TOKEN)?)?;
        if token.matches(&notify_token) {
            return wrong(NOTIFY_TOKEN, "must not be the same as MELVOR_BRIDGE_TOKEN");
        }
        let notify = notify(&required(NOTIFY_URL)?, &notify_token)?;

        let mut players: Vec<PlayerToken> = Vec::new();
        if let Some(list) = optional(PLAYERS)? {
            for name in names(&list)? {
                let variable = format!("MELVOR_BRIDGE_PLAYER_{}_TOKEN", name.to_ascii_uppercase());
                let theirs = self::token(&variable, required(&variable)?)?;
                if theirs.matches(&token)
                    || theirs.matches(&notify_token)
                    || players.iter().any(|earlier| theirs.matches(&earlier.token))
                {
                    return wrong(&variable, "must not be the same as another token");
                }
                players.push(PlayerToken {
                    name: name.to_owned(),
                    token: theirs,
                });
            }
        }

        let listen = match optional(LISTEN)? {
            None => SocketAddr::from(([127, 0, 0, 1], 8790)),
            Some(text) => loopback(LISTEN, &text)?,
        };

        let card = match (optional(CARD_TOKEN)?, optional(CARD_LISTEN)?) {
            (None, None) => None,
            (None, Some(_)) => {
                return wrong(CARD_LISTEN, "is set without MELVOR_BRIDGE_CARD_TOKEN");
            }
            (Some(text), address) => {
                let theirs = self::token(CARD_TOKEN, text)?;
                if theirs.matches(&token)
                    || theirs.matches(&notify_token)
                    || players.iter().any(|player| theirs.matches(&player.token))
                {
                    return wrong(CARD_TOKEN, "must not be the same as another token");
                }
                let address = match address {
                    None => SocketAddr::from(([127, 0, 0, 1], 8791)),
                    Some(text) => loopback(CARD_LISTEN, &text)?,
                };
                if (address.ip(), address.port()) == (listen.ip(), listen.port()) {
                    return wrong(CARD_LISTEN, "must not be the same as MELVOR_BRIDGE_LISTEN");
                }
                Some(Card {
                    token: theirs,
                    listen: address,
                })
            }
        };

        let gone_after = match optional(GONE_SECONDS)? {
            None => 300,
            Some(text) => match text.parse::<u64>() {
                Ok(seconds) if (120..=86400).contains(&seconds) => seconds,
                _ => return wrong(GONE_SECONDS, "must be a whole number from 120 to 86400"),
            },
        };

        let public_key = match optional(DISCORD_PUBLIC_KEY)? {
            None => None,
            Some(text) => Some(self::public_key(&text)?),
        };
        let owner = (OWNER, DISCORD_OWNER.to_owned());
        let others = players.iter().map(|player| {
            let name = player.name.to_ascii_uppercase();
            let variable = format!("MELVOR_BRIDGE_PLAYER_{name}_DISCORD");
            (player.name.as_str(), variable)
        });
        let mut users: Vec<(u64, String)> = Vec::new();
        for (name, variable) in std::iter::once(owner).chain(others) {
            match (public_key.is_some(), optional(&variable)?) {
                (true, Some(text)) => {
                    let Some(id) = user_id(&text) else {
                        return wrong(&variable, "must be a Discord user id");
                    };
                    if users.iter().any(|(earlier, _)| *earlier == id) {
                        return wrong(&variable, "must not be the same as another player's id");
                    }
                    users.push((id, name.to_owned()));
                }
                (true, None) => return wrong(&variable, "is missing"),
                (false, Some(_)) => {
                    return wrong(&variable, "is set without MELVOR_BRIDGE_DISCORD_PUBLIC_KEY");
                }
                (false, None) => {}
            }
        }
        let discord = public_key.map(|public_key| Discord { public_key, users });

        Ok(Settings {
            token,
            players,
            notify,
            listen,
            gone_after: Duration::from_secs(gone_after),
            discord,
            card,
        })
    }
}

/// An address to listen on.
fn loopback(name: &str, text: &str) -> Result<SocketAddr> {
    match text.parse::<SocketAddr>() {
        Ok(address) if address.ip().is_loopback() => Ok(address),
        Ok(_) => wrong(name, "must be a loopback address"),
        Err(_) => wrong(name, "must be an IP address and a port"),
    }
}

/// The names in the list, all of them checked, so that only a checked name gets into a variable's name and
/// from there into an error.
fn names(list: &str) -> Result<Vec<&str>> {
    let names: Vec<&str> = list.split(',').collect();
    if names.len() > MAX_OTHERS {
        return wrong(PLAYERS, "holds more than 15 names");
    }
    for (at, name) in names.iter().enumerate() {
        let shaped = name.len() <= 16
            && name.starts_with(|first: char| first.is_ascii_lowercase())
            && name
                .bytes()
                .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit());
        if !shaped {
            return wrong(
                PLAYERS,
                "must hold names of 1 to 16 lower-case letters and digits, each starting with a letter, \
                 with commas and no spaces between them",
            );
        }
        if *name == OWNER {
            return wrong(PLAYERS, "must not list the reserved name");
        }
        if names[..at].contains(name) {
            return wrong(PLAYERS, "lists a name twice");
        }
    }
    Ok(names)
}

/// A weak key is one under which a signature can be made up without the private key.
fn public_key(text: &str) -> Result<VerifyingKey> {
    let Some(bytes) = hex::<32>(text.as_bytes()) else {
        return wrong(DISCORD_PUBLIC_KEY, "must be 64 hex characters");
    };
    match VerifyingKey::from_bytes(&bytes) {
        Ok(key) if !key.is_weak() => Ok(key),
        _ => wrong(DISCORD_PUBLIC_KEY, "is not a usable Ed25519 public key"),
    }
}

fn token(name: &str, text: String) -> Result<Token> {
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
