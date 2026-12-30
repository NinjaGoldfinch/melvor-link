//! What the bridge remembers: the ids it has taken, the alerts that are open, the newest snapshot, and when
//! the game counts as gone. All of it is in memory.
//!
//! `now` is the time since the bridge started, by its own clock. The PC's times are never compared with it.

use crate::event::{GAME_EXPIRES_IN_SECONDS, GAME_KEY, HubEvent, SERVICE};
use crate::status::{self, LastActive};
use serde_json::{Map, Value};
use std::collections::{HashSet, VecDeque};
use std::time::Duration;

pub const MAX_IDS: usize = 1024;
pub const MAX_OPEN: usize = 256;
/// How long after a `hello` the mod has to send again what is still open.
pub const REPEAT_WAIT: Duration = Duration::from_secs(30);
/// How long after it was last passed on an open alert is passed on again, so that the hub does not close it.
pub const RENEW_AFTER: Duration = Duration::from_secs(20 * 60);

/// What became of a mod's alert.
#[derive(Debug)]
pub enum Alert {
    PassOn(Box<HubEvent>),
    /// Taken before.
    Repeated,
    Refused,
    /// From a connection that is no longer current.
    Stale,
    /// Of a player whose alerts go nowhere (see [`crate::players`]).
    Nowhere,
}

/// An alert that is open: what is needed to renew it and to resolve it.
struct Open {
    /// The mod's id, also when the event went out with one of the bridge's.
    id: String,
    key: String,
    /// From the mod's fields, which an event with a `body` goes out without. For the bridge's own "resolved".
    character: Option<String>,
    /// As it was last passed on for the mod.
    event: HubEvent,
    /// When it was last passed on, a renewal included.
    passed_on: Duration,
}

/// How a snapshot is kept.
pub trait Kept {
    fn keep(data: Value) -> Self;
}

/// Parsed, ready to be read.
impl Kept for Value {
    fn keep(data: Value) -> Self {
        data
    }
}

/// As compact text. A parsed value can take over a hundred times the room.
impl Kept for String {
    fn keep(data: Value) -> Self {
        let mut text = data.to_string();
        text.shrink_to_fit();
        text
    }
}

/// What the bridge has of every player: which connection is current, the newest snapshot, and what the last
/// one that was not null said was running. It makes no event for the hub.
pub struct Latest<S> {
    connections: u64,
    current: Option<u64>,
    snapshot: Option<(S, Duration)>,
    taken_at: Option<String>,
    /// None while the last snapshot was null, or before the first one.
    fresh_at: Option<Duration>,
    /// Of the last snapshot that was not null. A null one leaves it.
    last: Option<LastActive>,
}

impl<S> Default for Latest<S> {
    fn default() -> Self {
        Latest {
            connections: 0,
            current: None,
            snapshot: None,
            taken_at: None,
            fresh_at: None,
            last: None,
        }
    }
}

impl<S: Kept> Latest<S> {
    /// A good `hello`. It replaces the connection before it. The result is the new one's number.
    pub fn hello(&mut self) -> u64 {
        self.connections += 1;
        self.current = Some(self.connections);
        self.connections
    }

    /// True when it was the current connection.
    pub fn ended(&mut self, connection: u64) -> bool {
        let was_current = self.is_current(connection);
        if was_current {
            self.current = None;
        }
        was_current
    }

    pub fn is_current(&self, connection: u64) -> bool {
        self.current == Some(connection)
    }

    pub fn is_connected(&self) -> bool {
        self.current.is_some()
    }

    /// Whether the snapshot was fresh. One from a connection that is no longer current is not, and changes
    /// nothing. None when it is nonsense: not null and without a `taken_at`.
    pub fn on_snapshot(&mut self, connection: u64, now: Duration, data: Value) -> Option<bool> {
        if !self.is_current(connection) {
            return Some(false);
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
            // By `fresh_at`, so one sent again does not move it.
            self.last = self
                .fresh_at
                .map(|seen_at| status::last_active(&data, seen_at));
            fresh
        };
        self.snapshot = Some((S::keep(data), now));
        Some(fresh)
    }

    /// The newest snapshot and when it arrived.
    pub fn snapshot(&self) -> Option<(&S, Duration)> {
        self.snapshot.as_ref().map(|(data, at)| (data, *at))
    }

    /// When the last fresh snapshot came. None while the last one was null, or before the first one.
    pub fn fresh_at(&self) -> Option<Duration> {
        self.fresh_at
    }

    /// None before the first snapshot that was not null.
    pub fn last(&self) -> Option<&LastActive> {
        self.last.as_ref()
    }
}

struct Connection {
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
    latest: Latest<Value>,
    /// None while there is no current connection.
    connection: Option<Connection>,
    disconnected_at: Option<Duration>,
    /// The mod's ids, oldest first. True: the bridge itself has resolved that alert.
    ids: VecDeque<(String, bool)>,
    open: Vec<Open>,
    game: Game,
}

impl State {
    /// `started` is the wall-clock time of the start, since 1970.
    pub fn new(gone_after: Duration, started: Duration) -> State {
        State {
            gone_after,
            started,
            made: 0,
            latest: Latest::default(),
            connection: None,
            disconnected_at: None,
            ids: VecDeque::new(),
            open: Vec::new(),
            game: Game::Unsaid,
        }
    }

    /// The newest snapshot and when it arrived.
    pub fn snapshot(&self) -> Option<(&Value, Duration)> {
        self.latest.snapshot()
    }

    /// When the last fresh snapshot came.
    pub fn fresh_at(&self) -> Option<Duration> {
        self.latest.fresh_at()
    }

    /// See [`Latest::last`].
    pub fn last(&self) -> Option<&LastActive> {
        self.latest.last()
    }

    pub fn is_connected(&self) -> bool {
        self.latest.is_connected()
    }

    /// A good `hello`. It replaces the connection before it. The result is the new one's number.
    pub fn hello(&mut self, now: Duration) -> u64 {
        let before = self.open.iter().map(|open| open.key.clone()).collect();
        self.connection = Some(Connection {
            sent: HashSet::new(),
            check: Some((now + REPEAT_WAIT, before)),
        });
        self.disconnected_at = None;
        self.latest.hello()
    }

    pub fn ended(&mut self, connection: u64, now: Duration) {
        if self.latest.ended(connection) {
            self.connection = None;
            self.disconnected_at = Some(now);
        }
    }

    /// None when the snapshot is nonsense: not null and without a `taken_at`.
    pub fn on_snapshot(
        &mut self,
        connection: u64,
        now: Duration,
        data: Value,
    ) -> Option<Vec<HubEvent>> {
        // Before the snapshot takes its place: how long the game was away counts from it.
        let before = self.latest.fresh_at();
        let fresh = self.latest.on_snapshot(connection, now, data)?;
        if !fresh || self.game == Game::Running {
            return Some(Vec::new());
        }
        self.game = Game::Running;
        let away = before.map(|at| {
            let away = status::time_away(now.saturating_sub(at));
            format!("Away for {away}.")
        });
        let body = own_body(
            away,
            self.latest.last().and_then(|l| l.character.as_deref()),
        );
        Some(vec![self.game_event(
            now,
            "resolved",
            "\u{1f3ae} Melvor Idle 2 is running again",
            body,
        )])
    }

    pub fn alert(&mut self, connection: u64, now: Duration, data: &Value) -> Alert {
        if !self.latest.is_current(connection) {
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
                    key: key.clone(),
                    character: data.get("fields").and_then(status::character),
                    event: event.clone(),
                    passed_on: now,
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
                .latest
                .fresh_at()
                .is_some_and(|at| now.saturating_sub(at) >= self.gone_after)
        {
            self.game = Game::Gone;
            let last = self.latest.last();
            let activity = last
                .and_then(|last| last.activity.as_ref())
                .map(|activity| format!("Last activity: {activity}"));
            let body = own_body(activity, last.and_then(|last| last.character.as_deref()));
            let title = "\u{1f4a4} Melvor Idle 2 has stopped";
            events.push(self.game_event(now, "open", title, body));
        }

        if self
            .disconnected_at
            .is_some_and(|at| now.saturating_sub(at) >= self.gone_after)
        {
            for open in std::mem::take(&mut self.open) {
                events.push(self.resolve(open, now, "\u{1f4a4} The game is gone"));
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
                events.push(self.resolve(open, now, "\u{2705} No longer reported"));
            }
        }
        events
    }

    /// The open alert to pass on again, when one is due: the same event with a new id. One for each call,
    /// the one that was passed on longest ago first, so that many never fill the queue or the hub's rate
    /// limit.
    pub fn renewal(&mut self, now: Duration) -> Option<HubEvent> {
        let due = self
            .open
            .iter_mut()
            .filter(|open| now.saturating_sub(open.passed_on) >= RENEW_AFTER)
            .min_by_key(|open| open.passed_on)?;
        due.passed_on = now;
        let mut event = due.event.clone();
        // Not remembered: the ids in `ids` and in `open` are the mod's.
        event.id = self.new_id();
        Some(event)
    }

    fn resolve(&mut self, open: Open, now: Duration, title: &str) -> HubEvent {
        self.ids.retain(|(id, _)| *id != open.id);
        self.remember(open.id, true);
        self.own_event(
            now,
            (&open.event.kind, &open.event.severity, &open.key),
            "resolved",
            title,
            own_body(None, open.character.as_deref()),
        )
    }

    fn game_event(
        &mut self,
        now: Duration,
        state: &str,
        title: &str,
        body: Option<String>,
    ) -> HubEvent {
        self.own_event(now, ("game.gone", "info", GAME_KEY), state, title, body)
    }

    fn own_event(
        &mut self,
        now: Duration,
        (kind, severity, key): (&str, &str, &str),
        state: &str,
        title: &str,
        body: Option<String>,
    ) -> HubEvent {
        // Empty after the year 9999, which `main` refuses at the start.
        let occurred_at = status::wall_clock(self.started, now).unwrap_or_default();
        HubEvent {
            v: 1,
            id: self.new_id(),
            service: SERVICE.into(),
            kind: kind.into(),
            severity: severity.into(),
            state: Some(state.into()),
            dedupe_key: Some(key.into()),
            title: title.into(),
            body,
            fields: Map::new(),
            occurred_at,
            // Only `game.gone` is ever opened here.
            expires_in_seconds: (state == "open").then_some(GAME_EXPIRES_IN_SECONDS),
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

/// The body of one of the bridge's own events: a line and the character, of those that are known, with an
/// empty line between them.
fn own_body(line: Option<String>, character: Option<&str>) -> Option<String> {
    let parts: Vec<&str> = [line.as_deref(), character].into_iter().flatten().collect();
    (!parts.is_empty()).then(|| parts.join("\n\n"))
}
