mod common;

use common::card_json;
use melvor_bot::card::{Card, MAX};
use serde_json::{Value, json};

fn parse(value: &Value) -> Option<Card> {
    Card::parse(value.to_string().as_bytes())
}

#[test]
fn what_the_bridge_sends_is_taken_whole() {
    let mut value = card_json("Title", 0x3B_A55D, "2026-12-31T10:15:00Z");
    value["description"] = json!("Text");
    assert_eq!(parse(&value).unwrap().embed(), value);
    let only = json!({ "description": "Nothing yet", "color": 0 });
    assert_eq!(parse(&only).unwrap().embed(), only);
}

#[test]
fn the_size_limit() {
    let frame = r#"{"title":""}"#.len();
    let card = |length: usize| format!(r#"{{"title":"{}"}}"#, "a".repeat(length - frame));
    assert!(Card::parse(card(MAX).as_bytes()).is_some());
    assert!(Card::parse(card(MAX + 1).as_bytes()).is_none());
}

#[test]
fn anything_else_is_refused() {
    for text in [
        "", "[]", r#"["a"]"#, "1", "null", "\"a\"", "{}", "{", "{} {}",
    ] {
        assert!(Card::parse(text.as_bytes()).is_none(), "{text}");
    }
    for value in [
        json!({ "title": "a", "url": "https://example.invalid" }),
        json!({ "title": "a", "fields": [] }),
        json!({ "title": null }),
        json!({ "title": 1 }),
        json!({ "color": -1 }),
        json!({ "color": 16_777_216 }),
        json!({ "color": 1.5 }),
        json!({ "color": "1" }),
        json!({ "author": "a" }),
        json!({ "author": [] }),
        json!({ "author": {} }),
        json!({ "author": { "name": "a", "url": "b" } }),
        json!({ "author": { "name": null } }),
        json!({ "footer": { "icon_url": "a" } }),
        json!({ "footer": { "text": "a", "icon_url": "b" } }),
        json!({ "timestamp": 0 }),
    ] {
        assert!(parse(&value).is_none(), "{value}");
    }
}
