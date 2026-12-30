//! Made-up values the tests share.
#![allow(dead_code)]

use ed25519_dalek::{Signer, SigningKey};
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

pub const OWNER_ID: &str = "111111111111111111";
pub const ALICE_ID: &str = "2222222222222222222";
/// Sent in every interaction of the tests. None of them may reach the log.
pub const INTERACTION_TOKEN: &str = "made-up-interaction-token-5555555555";
pub const USER_NAME: &str = "made-up-user-name";
pub const NICK: &str = "made-up-nick";
pub const SIGNED_AT: &str = "1798507200";

/// Made from fixed bytes, so everybody knows its private half. It is for tests only.
pub fn signing_key() -> SigningKey {
    SigningKey::from_bytes(&[7; 32])
}

pub fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

/// The signature header's value: over the timestamp and then the body.
pub fn sign(timestamp: &str, body: &[u8]) -> String {
    let message = [timestamp.as_bytes(), body].concat();
    hex(&signing_key().sign(&message).to_bytes())
}

/// A command as Discord sends it, in a server or in a direct message.
pub fn command(user: &str, in_server: bool) -> Value {
    let mut command = json!({
        "type": 2,
        "token": INTERACTION_TOKEN,
        "data": { "name": "status" },
    });
    let user = json!({ "id": user, "username": USER_NAME });
    if in_server {
        command["member"] = json!({ "nick": NICK, "user": user });
    } else {
        command["user"] = user;
    }
    command
}

/// The text of an answer to a command. Every test reads one through here, so each is checked to be seen by
/// the asker alone and to mention nobody.
pub fn answer_text(body: &str) -> String {
    let answer: Value = serde_json::from_str(body).unwrap();
    assert_eq!(answer["type"], 4);
    let data = answer["data"].as_object().unwrap();
    assert_eq!(data["flags"], 64);
    assert_eq!(data["allowed_mentions"], json!({ "parse": [] }));
    assert!(!data.contains_key("content"));
    let embeds = data["embeds"].as_array().unwrap();
    assert_eq!(embeds.len(), 1);
    let embed = embeds[0].as_object().unwrap();
    assert_eq!(embed.keys().collect::<Vec<_>>(), ["description"]);
    embed["description"].as_str().unwrap().to_owned()
}

/// Texts of one player's snapshot that no other's holds. `who` is letters only.
pub fn markers(who: &str) -> [String; 4] {
    ["Hero", "Foe", "Skill", "Food"].map(|what| format!("{who}{what}"))
}

pub fn marked_snapshot(who: &str) -> Value {
    let [hero, foe, skill, food] = markers(who);
    json!({
        "taken_at": format!("{who}-1"),
        "character": hero,
        "action": { "target": foe, "skills": [{ "name": skill, "level": 5 }] },
        "combat": { "food": { "id": format!("MelvorBase:{food}"), "quantity": 3 } },
    })
}
