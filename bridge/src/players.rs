//! Who is who. Each player has a token, a current connection and a newest snapshot of their own.
//!
//! A player is taken from the connection, never from what a message says: what a message brings is applied
//! through the [`Connection`] that the `hello` gave.

use crate::Token;
use crate::event::HubEvent;
use crate::settings::{OWNER, PlayerToken};
use crate::state::{Alert, Latest, State};
use crate::status::LastActive;
use serde_json::Value;
use std::time::Duration;
use subtle::ConditionallySelectable;

/// One of the players in a [`Roster`].
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PlayerId(u32);

impl PlayerId {
    /// The position in the roster. The owner's is 0.
    pub fn index(self) -> usize {
        // A roster's position, so it fits.
        self.0 as usize
    }
}

/// The names and tokens, fixed at the start. The owner is first.
pub struct Roster(Vec<PlayerToken>);

impl Roster {
    pub fn new(owner: Token, others: Vec<PlayerToken>) -> Roster {
        let owner = PlayerToken {
            name: OWNER.to_owned(),
            token: owner,
        };
        Roster(std::iter::once(owner).chain(others).collect())
    }

    /// Whose token this is. It is compared with every one in constant time, without stopping at a match, so
    /// the time does not tell which one matched. A token of another length is answered early, which is
    /// accepted (see [`Token::matches`]).
    pub fn find(&self, token: &Token) -> Option<PlayerId> {
        const NOBODY: u32 = u32::MAX;
        let mut found = NOBODY;
        for (position, player) in self.0.iter().enumerate() {
            let index = u32::try_from(position).unwrap_or(NOBODY);
            found.conditional_assign(&index, player.token.same(token));
        }
        (found != NOBODY).then_some(PlayerId(found))
    }

    pub fn by_name(&self, name: &str) -> Option<PlayerId> {
        self.ids().find(|id| self.name(*id) == name)
    }

    pub fn name(&self, player: PlayerId) -> &str {
        &self.0[player.index()].name
    }

    pub fn ids(&self) -> impl Iterator<Item = PlayerId> + use<> {
        // The settings allow 16 players in all.
        (0..u32::try_from(self.0.len()).unwrap_or(0)).map(PlayerId)
    }
}

/// A player's connection, as its `hello` made it.
#[derive(Debug, Clone, Copy)]
pub struct Connection {
    player: PlayerId,
    number: u64,
}

impl Connection {
    pub fn player(self) -> PlayerId {
        self.player
    }

    /// Counted for each player apart, from 1. A higher one of the same player has replaced this one.
    pub fn number(self) -> u64 {
        self.number
    }
}

/// A newest snapshot, read back.
#[derive(Debug)]
pub struct Newest {
    pub data: Value,
    pub arrived: Duration,
    /// When the last fresh one came. None when the snapshot is null.
    pub fresh_at: Option<Duration>,
    /// Of the last snapshot that was not null. None before the first one.
    pub last: Option<LastActive>,
}

enum Player {
    Owner(Box<State>),
    Other(Latest<String>),
}

/// What the bridge remembers of each player.
///
/// The alerts rule is here and nowhere else: **only the owner's alerts reach the hub.** The owner has a
/// [`State`]. Another player has only a [`Latest`], which can make no event for the hub and keeps nothing of
/// an alert: only the newest snapshot, when a fresh one last came, and what the last one that was not null
/// said was running. So only the owner's open alerts are ever renewed. Its snapshot is kept as text, so that many of them fit in little memory.
pub struct Players {
    players: Vec<Player>,
    started: Duration,
}

impl Players {
    /// `started` is the wall-clock time of the start, since 1970.
    pub fn new(roster: &Roster, gone_after: Duration, started: Duration) -> Players {
        let players = roster.ids().map(|id| match id.index() {
            0 => Player::Owner(Box::new(State::new(gone_after, started))),
            _ => Player::Other(Latest::default()),
        });
        Players {
            players: players.collect(),
            started,
        }
    }

    /// The wall-clock time of the start, since 1970.
    pub fn started(&self) -> Duration {
        self.started
    }

    /// A good `hello`. It replaces the same player's connection before it.
    pub fn hello(&mut self, player: PlayerId, now: Duration) -> Connection {
        let number = match &mut self.players[player.index()] {
            Player::Owner(state) => state.hello(now),
            Player::Other(latest) => latest.hello(),
        };
        Connection { player, number }
    }

    /// None when the snapshot is nonsense.
    pub fn on_snapshot(
        &mut self,
        connection: Connection,
        now: Duration,
        data: Value,
    ) -> Option<Vec<HubEvent>> {
        match &mut self.players[connection.player.index()] {
            Player::Owner(state) => state.on_snapshot(connection.number, now, data),
            Player::Other(latest) => {
                latest.on_snapshot(connection.number, now, data)?;
                Some(Vec::new())
            }
        }
    }

    pub fn alert(&mut self, connection: Connection, now: Duration, data: &Value) -> Alert {
        match &mut self.players[connection.player.index()] {
            Player::Owner(state) => state.alert(connection.number, now, data),
            Player::Other(_) => Alert::Nowhere,
        }
    }

    pub fn ended(&mut self, connection: Connection, now: Duration) {
        match &mut self.players[connection.player.index()] {
            Player::Owner(state) => state.ended(connection.number, now),
            Player::Other(latest) => {
                latest.ended(connection.number);
            }
        }
    }

    /// What time alone brings about.
    pub fn tick(&mut self, now: Duration) -> Vec<HubEvent> {
        let states = self.players.iter_mut().filter_map(|player| match player {
            Player::Owner(state) => Some(state),
            Player::Other(_) => None,
        });
        states.flat_map(|state| state.tick(now)).collect()
    }

    /// The open alert to pass on again, when one is due (see [`State::renewal`]).
    pub fn renewal(&mut self, now: Duration) -> Option<HubEvent> {
        self.players.iter_mut().find_map(|player| match player {
            Player::Owner(state) => state.renewal(now),
            Player::Other(_) => None,
        })
    }

    /// Whether the player has a current connection.
    pub fn is_connected(&self, player: PlayerId) -> bool {
        match &self.players[player.index()] {
            Player::Owner(state) => state.is_connected(),
            Player::Other(latest) => latest.is_connected(),
        }
    }

    /// None before the first snapshot.
    pub fn snapshot(&self, player: PlayerId) -> Option<Newest> {
        let (data, arrived, fresh_at, last) = match &self.players[player.index()] {
            Player::Owner(state) => {
                let (data, arrived) = state.snapshot()?;
                (data.clone(), arrived, state.fresh_at(), state.last())
            }
            Player::Other(latest) => {
                let (text, arrived) = latest.snapshot()?;
                let data = serde_json::from_str(text).ok()?;
                (data, arrived, latest.fresh_at(), latest.last())
            }
        };
        Some(Newest {
            data,
            arrived,
            fresh_at,
            last: last.cloned(),
        })
    }
}
