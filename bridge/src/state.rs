//! What the bridge remembers: the ids it has taken, the alerts that are open, the newest snapshot, and when
//! the game counts as gone. All of it is in memory.
//!
//! `now` is the time since the bridge started, by its own clock. The PC's times are never compared with it.

use crate::event::{EXPIRES_IN_SECONDS, GAME_KEY, HubEvent, MAX_TEXT, SERVICE};
use serde_json::{Map, Value};
use std::collections::{HashSet, VecDeque};
use std::fmt::Write;
use std::time::{Duration, UNIX_EPOCH};

pub const MAX_IDS: usize = 1024;
pub const MAX_OPEN: usize = 256;
/// How long after a `hello` the mod has to send again what is still open.
pub const REPEAT_WAIT: Duration = Duration::from_secs(30);

/// What became of a mod's alert.
#[derive(Debug)]
pub enum Alert {
    PassOn(Box<HubEvent>),
    /// Taken before.
    Repeated,
    Refused,
    /// From a connection that is no longer current.
    Stale,
}

/// An alert that is open: only what is needed to resolve it.
struct Open {
    id: String,
    kind: String,
    severity: String,
    key: String,
    character: Option<String>,
}

struct Connection {
    number: u64,
    /// The keys it has sent.
    sent: HashSet<String>,
    /// When to resolve what was open before it, and those keys.
    check: Option<(Duration, Vec<String>)>,
}

#[derive(PartialEq)]
enum Game {
    /// Nothing said since the bridge started.
    Unsaid,
    Running,
    Gone,
}

pub struct State {
    gone_after: Duration,
    started: Duration,
    made: u64,
    connections: u64,
    connection: Option<Connection>,
    disconnected_at: Option<Duration>,
    /// The mod's ids, oldest first. True: the bridge itself has resolved that alert.
    ids: VecDeque<(String, bool)>,
    open: Vec<Open>,
    snapshot: Option<(Value, Duration)>,
    taken_at: Option<String>,
    /// None while the last snapshot was null, or before the first one.
    fresh_at: Option<Duration>,
    game: Game,
}

impl State {
    /// `started` is the wall-clock time of the start, since 1970.
    pub fn new(gone_after: Duration, started: Duration) -> State {
        State {
            gone_after,
            started,
            made: 0,
            connections: 0,
            connection: None,
            disconnected_at: None,
            ids: VecDeque::new(),
            open: Vec::new(),
            snapshot: None,
            taken_at: None,
            fresh_at: None,
            game: Game::Unsaid,
        }
    }

    /// The newest snapshot and when it arrived.
    pub fn snapshot(&self) -> Option<(&Value, Duration)> {
        self.snapshot.as_ref().map(|(data, at)| (data, *at))
    }

    /// A good `hello`. It replaces the connection before it. The result is the new one's number.
    pub fn hello(&mut self, now: Duration) -> u64 {
        self.connections += 1;
        let before = self.open.iter().map(|open| open.key.clone()).collect();
        self.connection = Some(Connection {
            number: self.connections,
            sent: HashSet::new(),
            check: Some((now + REPEAT_WAIT, before)),
        });
        self.disconnected_at = None;
        self.connections
    }

    pub fn ended(&mut self, connection: u64, now: Duration) {
        if self.is_current(connection) {
            self.connection = None;
            self.disconnected_at = Some(now);
        }
    }

    fn is_current(&self, connection: u64) -> bool {
        self.connection
            .as_ref()
            .is_some_and(|c| c.number == connection)
    }

    /// None when the snapshot is nonsense: not null and without a `taken_at`.
    pub fn on_snapshot(
        &mut self,
        connection: u64,
        now: Duration,
        data: Value,
    ) -> Option<Vec<HubEvent>> {
        if !self.is_current(connection) {
            return Some(Vec::new());
        }
        let fresh = if data.is_null() {
            self.taken_at = None;
            self.fresh_at = None;
            true
        } else {
            let taken_at = data.get("taken_at")?.as_str()?;
            // The mod sends its newest snapshot again after reconnecting, even if the game is frozen.
            let fresh = self.taken_at.as_deref() != Some(taken_at);
            if fresh {
                self.taken_at = Some(taken_at.to_owned());
                self.fresh_at = Some(now);
            }
            fresh
        };
        self.snapshot = Some((data, now));
        if !fresh || self.game == Game::Running {
            return Some(Vec::new());
        }
        self.game = Game::Running;
        Some(vec![self.game_event(
            now,
            "resolved",
            "Melvor Idle 2 is running again",
        )])
    }

    pub fn alert(&mut self, connection: u64, data: &Value) -> Alert {
        if !self.is_current(connection) {
            return Alert::Stale;
        }
        let Some(mut event) = HubEvent::from_mod(data) else {
            return Alert::Refused;
        };
        if let (Some(key), Some(current)) = (&event.dedupe_key, &mut self.connection) {
            current.sent.insert(key.clone());
        }

        let mod_id = event.id.clone();
        let listed = self.ids.iter_mut().find(|(id, _)| *id == mod_id);
        match listed {
            // Resolved by the bridge and sent again: it is still open in the game. The hub would drop the
            // old id.
            Some((_, resolved @ true)) if event.is_open() => {
                *resolved = false;
                event.id = self.new_id();
            }
            Some(_) => return Alert::Repeated,
            None if self.open.iter().any(|open| open.id == mod_id) => return Alert::Repeated,
            None => self.remember(mod_id.clone(), false),
        }

        if let Some(key) = &event.dedupe_key {
            self.open.retain(|open| open.key != *key);
            if event.is_open() && self.open.len() < MAX_OPEN {
                self.open.push(Open {
                    id: mod_id,
                    kind: event.kind.clone(),
                    severity: event.severity.clone(),
                    key: key.clone(),
                    character: character(event.fields.get("character")),
                });
            }
        }
        Alert::PassOn(Box::new(event))
    }

    /// What time alone brings about.
    pub fn tick(&mut self, now: Duration) -> Vec<HubEvent> {
        let mut events = Vec::new();

        if self.game != Game::Gone
            && self
                .fresh_at
                .is_some_and(|at| now.saturating_sub(at) >= self.gone_after)
        {
            self.game = Game::Gone;
            events.push(self.game_event(now, "open", "Melvor Idle 2 has stopped"));
        }

        if self
            .disconnected_at
            .is_some_and(|at| now.saturating_sub(at) >= self.gone_after)
        {
            for open in std::mem::take(&mut self.open) {
                events.push(self.resolve(open, now, "The game is gone"));
            }
        }

        let due = self
            .connection
            .as_mut()
            .and_then(|c| c.check.take_if(|(at, _)| now >= *at));
        if let Some((_, before)) = due {
            let (ended, kept) = std::mem::take(&mut self.open)
                .into_iter()
                .partition(|open| {
                    before.contains(&open.key)
                        && self
                            .connection
                            .as_ref()
                            .is_some_and(|c| !c.sent.contains(&open.key))
                });
            self.open = kept;
            let ended: Vec<Open> = ended;
            for open in ended {
                events.push(self.resolve(open, now, "No longer reported"));
            }
        }
        events
    }

    fn resolve(&mut self, open: Open, now: Duration, title: &str) -> HubEvent {
        self.ids.retain(|(id, _)| *id != open.id);
        self.remember(open.id, true);
        self.own_event(
            now,
            (&open.kind, &open.severity, &open.key),
            "resolved",
            title,
            open.character,
        )
    }

    fn game_event(&mut self, now: Duration, state: &str, title: &str) -> HubEvent {
        let character = self
            .snapshot
            .as_ref()
            .and_then(|(data, _)| character(data.get("character")));
        self.own_event(
            now,
            ("game.gone", "info", GAME_KEY),
            state,
            title,
            character,
        )
    }

    fn own_event(
        &mut self,
        now: Duration,
        (kind, severity, key): (&str, &str, &str),
        state: &str,
        title: &str,
        character: Option<String>,
    ) -> HubEvent {
        let mut fields = Map::new();
        if let Some(character) = character {
            fields.insert("character".into(), character.into());
        }
        let mut occurred_at = String::new();
        if let Some(time) = UNIX_EPOCH.checked_add(self.started.saturating_add(now)) {
            // It fails after the year 9999, which `main` refuses at the start.
            let _ = write!(occurred_at, "{}", humantime::format_rfc3339_millis(time));
        }
        HubEvent {
            v: 1,
            id: self.new_id(),
            service: SERVICE.into(),
            kind: kind.into(),
            severity: severity.into(),
            state: Some(state.into()),
            dedupe_key: Some(key.into()),
            title: title.into(),
            fields,
            occurred_at,
            expires_in_seconds: (state == "open").then_some(EXPIRES_IN_SECONDS),
        }
    }

    /// Never used again, also after a restart.
    fn new_id(&mut self) -> String {
        self.made += 1;
        format!("bridge-{}:{}", self.started.as_millis(), self.made)
    }

    fn remember(&mut self, id: String, resolved: bool) {
        self.ids.push_back((id, resolved));
        if self.ids.len() > MAX_IDS {
            self.ids.pop_front();
        }
    }
}

fn character(value: Option<&Value>) -> Option<String> {
    value?
        .as_str()
        .filter(|name| name.chars().count() <= MAX_TEXT)
        .map(str::to_owned)
}
