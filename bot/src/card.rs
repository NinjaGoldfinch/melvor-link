//! The card as the bridge gives it, checked. What goes to Discord is built from a [`Card`], never from the
//! bytes that came.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use serde_json::{Map, Value, json};

/// The most bytes a card may take.
pub const MAX: usize = 16 * 1024;

/// An embed with only the keys the bridge sends.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Card {
    author: Option<String>,
    title: Option<String>,
    description: Option<String>,
    color: Option<u32>,
    footer: Option<String>,
    timestamp: Option<String>,
}

impl Card {
    /// None for more than [`MAX`] bytes, anything but a JSON object, an empty one, another key, or a value of
    /// the wrong type.
    pub fn parse(bytes: &[u8]) -> Option<Card> {
        if bytes.len() > MAX {
            return None;
        }
        // By hand: a derived `Deserialize` would also take a list for a struct.
        let map: Map<String, Value> = serde_json::from_slice(bytes).ok()?;
        if map.is_empty() {
            return None;
        }
        let mut card = Card::default();
        for (key, value) in &map {
            match key.as_str() {
                "author" => card.author = Some(only(value, "name")?),
                "title" => card.title = Some(text(value)?),
                "description" => card.description = Some(text(value)?),
                "color" => {
                    let color = value.as_u64().filter(|color| *color <= 0x00FF_FFFF)?;
                    card.color = Some(u32::try_from(color).ok()?);
                }
                "footer" => card.footer = Some(only(value, "text")?),
                "timestamp" => card.timestamp = Some(text(value)?),
                _ => return None,
            }
        }
        Some(card)
    }

    /// The title and the colour: a change of these is shown at once.
    pub fn headline(&self) -> (Option<&str>, Option<u32>) {
        (self.title.as_deref(), self.color)
    }

    /// The embed for Discord.
    pub fn embed(&self) -> Value {
        let mut map = Map::new();
        let fields = [
            (
                "author",
                self.author.as_ref().map(|name| json!({ "name": name })),
            ),
            ("title", self.title.as_ref().map(|title| json!(title))),
            (
                "description",
                self.description.as_ref().map(|text| json!(text)),
            ),
            ("color", self.color.map(|color| json!(color))),
            (
                "footer",
                self.footer.as_ref().map(|text| json!({ "text": text })),
            ),
            ("timestamp", self.timestamp.as_ref().map(|time| json!(time))),
        ];
        for (key, value) in fields {
            if let Some(value) = value {
                map.insert(key.to_owned(), value);
            }
        }
        Value::Object(map)
    }
}

fn text(value: &Value) -> Option<String> {
    value.as_str().map(str::to_owned)
}

/// The text of an object that holds `key` and nothing else.
fn only(value: &Value, key: &str) -> Option<String> {
    let map = value.as_object()?;
    if map.len() != 1 {
        return None;
    }
    text(map.get(key)?)
}
