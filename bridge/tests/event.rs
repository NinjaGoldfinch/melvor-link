mod common;

use common::{alert, example, has_null};
use melvor_bridge::event::{HubEvent, loggable_kind};
use serde_json::{Value, json};

fn built(data: &Value) -> Value {
    serde_json::to_value(HubEvent::from_mod(data).expect("refused")).unwrap()
}

#[test]
fn every_example_comes_out_without_a_null() {
    let folder = concat!(env!("CARGO_MANIFEST_DIR"), "/../contract/examples");
    let mut seen = 0;
    for entry in std::fs::read_dir(folder).unwrap() {
        let text = std::fs::read_to_string(entry.unwrap().path()).unwrap();
        let message: Value = serde_json::from_str(&text).unwrap();
        if message["type"] != "event" {
            continue;
        }
        let raw_fields = message["data"]["fields"]
            .as_object()
            .expect("example fields must be an object");
        for (key, value) in raw_fields {
            assert!(
                matches!(
                    value,
                    Value::String(_) | Value::Number(_) | Value::Bool(_) | Value::Null
                ),
                "unexpected field type for {key}: {value}"
            );
        }
        let event = built(&message["data"]);
        assert!(!has_null(&event));
        for key in [
            "v",
            "id",
            "service",
            "kind",
            "severity",
            "title",
            "fields",
            "occurred_at",
        ] {
            assert!(event.get(key).is_some(), "{key}");
        }
        seen += 1;
    }
    assert_eq!(seen, 5);
}

#[test]
fn a_death() {
    assert_eq!(
        built(&example("death-event.json")["data"]),
        json!({
            "v": 1,
            "id": "a1b2:death:4",
            "service": "melvor-idle-2",
            "kind": "combat.death",
            "severity": "error",
            "title": "Died, lost 1 MelvorBase:ExampleHelmet",
            "fields": {
                "character": "ExampleCharacter",
                "item_id": "MelvorBase:ExampleHelmet",
                "quantity": 1
            },
            "occurred_at": "2026-12-29T08:10:00+13:00"
        })
    );
}

#[test]
fn food_that_is_no_longer_low() {
    assert_eq!(
        built(&example("food-resolved-event.json")["data"]),
        json!({
            "v": 1,
            "id": "a1b2:food:3",
            "service": "melvor-idle-2",
            "kind": "combat.food_low",
            "severity": "error",
            "state": "resolved",
            "dedupe_key": "melvor-idle-2:ExampleCharacter:food",
            "title": "Food is no longer low",
            "fields": {
                "character": "ExampleCharacter",
                "item_id": "MelvorBase:ExampleFood",
                "quantity": 500
            },
            "occurred_at": "2026-12-29T07:02:00+13:00"
        })
    );
}

#[test]
fn supply_that_is_low_and_resolved() {
    assert_eq!(
        built(&example("supply-low-event.json")["data"]),
        json!({
            "v": 1,
            "id": "a1b2:supply:5",
            "service": "melvor-idle-2",
            "kind": "activity.supply_low",
            "severity": "warn",
            "state": "open",
            "dedupe_key": "melvor-idle-2:ExampleCharacter:supply",
            "expires_in_seconds": 7200,
            "title": "Low Example Trap: 20 left",
            "fields": {
                "character": "ExampleCharacter",
                "item_id": "MelvorBase:ExampleTrap",
                "item": "Example Trap",
                "quantity": 20,
                "runs_out_at": "2026-12-29T08:55:00+13:00"
            },
            "occurred_at": "2026-12-29T08:30:00+13:00"
        })
    );

    assert_eq!(
        built(&example("supply-resolved-event.json")["data"]),
        json!({
            "v": 1,
            "id": "a1b2:supply:6",
            "service": "melvor-idle-2",
            "kind": "activity.supply_low",
            "severity": "warn",
            "state": "resolved",
            "dedupe_key": "melvor-idle-2:ExampleCharacter:supply",
            "title": "Example Trap is no longer low",
            "fields": {
                "character": "ExampleCharacter",
                "item_id": "MelvorBase:ExampleTrap",
                "item": "Example Trap",
                "quantity": 500,
                "runs_out_at": "2026-12-29T18:57:00+13:00"
            },
            "occurred_at": "2026-12-29T08:32:00+13:00"
        })
    );

    let mut no_longer_used = example("supply-resolved-event.json")["data"].clone();
    no_longer_used["title"] = json!("Example Trap is no longer used");
    no_longer_used["fields"]["quantity"] = Value::Null;
    no_longer_used["fields"]["runs_out_at"] = Value::Null;
    let built_unused = built(&no_longer_used);
    let fields = built_unused["fields"].as_object().unwrap();
    assert!(!fields.contains_key("quantity"));
    assert!(!fields.contains_key("runs_out_at"));
    assert_eq!(fields["item_id"], "MelvorBase:ExampleTrap");
    assert_eq!(fields["item"], "Example Trap");
}

#[test]
fn an_open_one_with_a_key_expires_and_other_keys_are_not_copied() {
    let mut data = alert("a:food:1", "food", "open");
    for key in ["body", "quote", "url", "needs_action"] {
        data[key] = json!("x");
    }
    data["expires_in_seconds"] = json!(1);
    let event = built(&data);
    assert_eq!(event["expires_in_seconds"], 7200);
    assert_eq!(event.as_object().unwrap().len(), 11);

    // A key and no state is open, as the hub reads it.
    data.as_object_mut().unwrap().remove("state");
    assert_eq!(built(&data)["expires_in_seconds"], 7200);

    data["dedupe_key"] = Value::Null;
    assert!(built(&data).get("expires_in_seconds").is_none());
}

#[test]
fn an_event_takes_at_most_4096_bytes_as_json() {
    let mut data = alert("a:food:1", "food", "open");
    data["title"] = json!("");
    let room = 4096 - serde_json::to_vec(&built(&data)).unwrap().len();
    // What is not copied does not count.
    data["body"] = json!("a".repeat(5000));
    data["title"] = json!("a".repeat(room));
    assert_eq!(serde_json::to_vec(&built(&data)).unwrap().len(), 4096);
    data["title"] = json!("a".repeat(room + 1));
    assert!(HubEvent::from_mod(&data).is_none());
}

#[test]
fn an_event_has_at_most_25_fields() {
    let mut data = alert("a:food:1", "food", "open");
    data["fields"] = json!({});
    for number in 0..25 {
        data["fields"][format!("f{number}")] = json!(number);
    }
    // A null is left out, so it does not count.
    data["fields"]["none"] = Value::Null;
    assert_eq!(built(&data)["fields"].as_object().unwrap().len(), 25);
    data["fields"]["one_more"] = json!(true);
    assert!(HubEvent::from_mod(&data).is_none());
}

#[test]
fn a_missing_or_wrong_key_refuses_the_event() {
    let good = alert("a:food:1", "food", "open");
    for key in [
        "v",
        "id",
        "service",
        "kind",
        "severity",
        "title",
        "fields",
        "occurred_at",
    ] {
        for value in [None, Some(Value::Null), Some(json!(2))] {
            let mut data = good.clone();
            match value {
                Some(value) => data[key] = value,
                None => {
                    data.as_object_mut().unwrap().remove(key);
                }
            }
            assert!(HubEvent::from_mod(&data).is_none(), "{key}: {data}");
        }
    }
    let long = "a".repeat(201);
    for (key, value) in [
        ("id", json!(long)),
        ("id", json!("")),
        ("service", json!("melvor-idle-3")),
        ("state", json!("closed")),
        ("state", json!(1)),
        ("dedupe_key", json!(1)),
        ("dedupe_key", json!("other:food")),
        ("dedupe_key", json!(format!("melvor-idle-2:{long}"))),
        ("dedupe_key", json!("melvor-idle-2:game")),
        ("fields", json!([])),
        ("fields", json!({ "a": [null] })),
        ("fields", json!({ "a": { "b": null } })),
    ] {
        let mut data = good.clone();
        data[key] = value;
        assert!(HubEvent::from_mod(&data).is_none(), "{key}: {data}");
    }
    assert!(HubEvent::from_mod(&json!("text")).is_none());
}

#[test]
fn only_something_shaped_like_a_kind_is_logged() {
    for good in ["combat.food_low", "game.gone", "a.b.c"] {
        assert_eq!(loggable_kind(good), good);
    }
    let long = format!("combat.{}", "a".repeat(40));
    for bad in [
        "abcdefghijklmnopqrstuvwxyzabcdefgh",
        "combat.",
        "Combat.food",
        "combat.food low",
        "a.1",
        &long,
    ] {
        assert_eq!(loggable_kind(bad), "other", "{bad}");
    }
}
