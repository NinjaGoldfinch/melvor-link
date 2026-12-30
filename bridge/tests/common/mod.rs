//! Made-up values the tests share.
#![allow(dead_code)]

use serde_json::{Value, json};

pub const MOD_TOKEN: &str = "made-up-mod-token-000000000000000000";
pub const NOTIFY_TOKEN: &str = "made-up-notify-token-11111111111111111";
pub const ALICE_TOKEN: &str = "made-up-alice-token-333333333333333333";
pub const BOB_TOKEN: &str = "made-up-bob-token-44444444444444444444";
pub const CHARACTER: &str = "ExampleCharacter";

pub fn example(name: &str) -> Value {
    let path = format!("{}/../contract/examples/{name}", env!("CARGO_MANIFEST_DIR"));
    serde_json::from_str(&std::fs::read_to_string(path).unwrap()).unwrap()
}

/// An alert as the mod sends it in `data`.
pub fn alert(id: &str, name: &str, state: &str) -> Value {
    json!({
        "v": 1,
        "id": id,
        "service": "melvor-idle-2",
        "kind": "combat.food_low",
        "severity": "warn",
        "state": state,
        "dedupe_key": format!("melvor-idle-2:{CHARACTER}:{name}"),
        "title": "Low food: 18 left",
        "fields": { "character": CHARACTER, "item_id": "MelvorBase:ExampleFood" },
        "occurred_at": "2026-12-29T06:30:00+13:00"
    })
}

pub fn snapshot(taken_at: &str) -> Value {
    json!({ "taken_at": taken_at, "character": CHARACTER })
}

pub fn has_null(value: &Value) -> bool {
    match value {
        Value::Null => true,
        Value::Array(list) => list.iter().any(has_null),
        Value::Object(map) => map.values().any(has_null),
        _ => false,
    }
}
