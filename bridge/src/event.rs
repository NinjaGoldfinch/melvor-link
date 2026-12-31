//! The events the hub gets. It refuses null, so a null is left out, and only the listed keys are copied.

use serde::Serialize;
use serde_json::{Map, Value};

pub const SERVICE: &str = "melvor-idle-2";
/// The bridge's own key for `game.gone`. The mod may not use it.
pub const GAME_KEY: &str = "melvor-idle-2:game";
/// Two hours: the hub closes an open alert by itself if it is not sent again in that time. The bridge renews
/// it while it is open (see [`crate::state::State::renewal`]).
pub const ALERT_EXPIRES_IN_SECONDS: u32 = 7200;
/// Seven days, for `game.gone`: nothing renews it, and the game can stay closed for days.
pub const GAME_EXPIRES_IN_SECONDS: u32 = 604800;
/// The most an event made from a mod's alert takes as JSON, in bytes.
pub const MAX_EVENT: usize = 4096;
/// The hub refuses more. Many small fields also take far more memory than their JSON.
pub const MAX_FIELDS: usize = 25;
/// The hub's limit for `id` and `dedupe_key`, in characters.
pub const MAX_TEXT: usize = 200;
/// The most characters of a mod's `body` that are passed on. The hub takes more.
pub const MAX_BODY: usize = 600;

#[derive(Debug, Clone, Serialize)]
pub struct HubEvent {
    pub v: u32,
    pub id: String,
    pub service: String,
    pub kind: String,
    pub severity: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub state: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub dedupe_key: Option<String>,
    pub title: String,
    /// The alert's text. The hub escapes it for Discord, so it holds no backslashes of its own.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub body: Option<String>,
    pub fields: Map<String, Value>,
    pub occurred_at: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expires_in_seconds: Option<u32>,
}

impl HubEvent {
    /// Builds a new event from the `data` of a mod's `event`, or refuses it.
    pub fn from_mod(data: &Value) -> Option<HubEvent> {
        let data = data.as_object()?;
        let text = |key: &str| data.get(key)?.as_str().map(str::to_owned);
        // Absent and null are the same; anything but a string refuses the event.
        let optional = |key: &str| match data.get(key) {
            None | Some(Value::Null) => Some(None),
            Some(Value::String(text)) => Some(Some(text.clone())),
            Some(_) => None,
        };

        if data.get("v")?.as_u64() != Some(1) {
            return None;
        }
        let id = text("id").filter(|id| fits(id))?;
        let service = text("service").filter(|service| service == SERVICE)?;
        let state = optional("state")?;
        if !matches!(state.as_deref(), None | Some("open" | "resolved")) {
            return None;
        }
        let dedupe_key = optional("dedupe_key")?;
        if let Some(key) = &dedupe_key
            && (!fits(key) || !key.starts_with("melvor-idle-2:") || key == GAME_KEY)
        {
            return None;
        }

        let mut fields = Map::new();
        for (name, value) in data.get("fields")?.as_object()? {
            match value {
                Value::Null => {}
                // So that no null can hide in one. The mod never sends one.
                Value::Array(_) | Value::Object(_) => return None,
                _ => {
                    fields.insert(name.clone(), value.clone());
                }
            }
        }

        let mut event = HubEvent {
            v: 1,
            id,
            service,
            kind: text("kind")?,
            severity: text("severity")?,
            state,
            dedupe_key,
            title: text("title")?,
            body: None,
            fields,
            occurred_at: text("occurred_at")?,
            expires_in_seconds: None,
        };
        event.expires_in_seconds = event.is_open().then_some(ALERT_EXPIRES_IN_SECONDS);
        // The bridge keeps an open one whole, so both are limits on what it holds. They count the event with
        // its `fields` and without a `body`, so that a `body` never loses an alert.
        if event.fields.len() > MAX_FIELDS || serde_json::to_vec(&event).ok()?.len() > MAX_EVENT {
            return None;
        }
        let body = data
            .get("body")
            .and_then(Value::as_str)
            .filter(|body| !body.trim().is_empty() && body.chars().count() <= MAX_BODY);
        if let Some(body) = body {
            // The text says all that the fields did. JSON escapes can still make it too large to keep.
            let told = HubEvent {
                body: Some(body.to_owned()),
                fields: Map::new(),
                ..event.clone()
            };
            if serde_json::to_vec(&told).ok()?.len() <= MAX_EVENT {
                return Some(told);
            }
        }
        Some(event)
    }

    /// Open, as the hub reads it: it has a key and is not resolved.
    pub fn is_open(&self) -> bool {
        self.dedupe_key.is_some() && self.state.as_deref() != Some("resolved")
    }

    /// What a log line says about this event.
    pub fn summary(&self) -> String {
        let state = match self.state.as_deref() {
            Some("resolved") => "resolved",
            Some(_) => "open",
            None if self.dedupe_key.is_some() => "open",
            None => "no state",
        };
        format!("{} ({state})", loggable_kind(&self.kind))
    }
}

fn fits(text: &str) -> bool {
    !text.is_empty() && text.chars().count() <= MAX_TEXT
}

/// `kind` comes from the mod, so it is written only when it has the shape of one: words of a to z and `_`,
/// joined by at least one dot, at most 40 characters. A token does not pass as that.
pub fn loggable_kind(kind: &str) -> &str {
    let word = |w: &str| !w.is_empty() && w.bytes().all(|b| b.is_ascii_lowercase() || b == b'_');
    if kind.len() <= 40 && kind.contains('.') && kind.split('.').all(word) {
        kind
    } else {
        "other"
    }
}
