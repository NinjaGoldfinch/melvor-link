mod common;

use common::{alert, example, has_null};
use melvor_bridge::event::{HubEvent, MAX_BODY, loggable_kind};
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
        assert_eq!(event.get("body"), Some(&message["data"]["body"]));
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

        let mut without_body = message["data"].clone();
        without_body.as_object_mut().unwrap().remove("body");
        let stripped = built(&without_body);
        assert!(!has_null(&stripped));
        assert!(stripped.get("body").is_none());
        seen += 1;
    }
    assert_eq!(seen, 8);
}

#[test]
fn a_death() {
    assert_eq!(
        built(&example("death-event.json")["data"]),
        json!({
            "v": 1,
            "id": "a1b2:death:5",
            "service": "melvor-idle-2",
            "kind": "combat.death",
            "severity": "error",
            "title": "💀 You died to Example Enemy",
            "body": "Lost: 1 Example Helmet.\n\nExampleCharacter",
            "fields": {},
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
            "id": "a1b2:food_out:4",
            "service": "melvor-idle-2",
            "kind": "combat.food_out",
            "severity": "error",
            "state": "resolved",
            "dedupe_key": "melvor-idle-2:ExampleCharacter:food_out",
            "title": "✅ Example Food restocked",
            "body": "500 left.\n\nExampleCharacter · Fighting: Example Enemy",
            "fields": {},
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
            "id": "a1b2:supply:6",
            "service": "melvor-idle-2",
            "kind": "activity.supply_low",
            "severity": "warn",
            "state": "open",
            "dedupe_key": "melvor-idle-2:ExampleCharacter:supply",
            "expires_in_seconds": 7200,
            "title": "🪤 Example Trap running low",
            "body": "20 left, gone in about 25 minutes (8:55 am).\n\nExampleCharacter · Hunting: Example Prey",
            "fields": {},
            "occurred_at": "2026-12-29T08:30:00+13:00"
        })
    );

    assert_eq!(
        built(&example("supply-resolved-event.json")["data"]),
        json!({
            "v": 1,
            "id": "a1b2:supply:7",
            "service": "melvor-idle-2",
            "kind": "activity.supply_low",
            "severity": "warn",
            "state": "resolved",
            "dedupe_key": "melvor-idle-2:ExampleCharacter:supply",
            "title": "✅ Example Trap restocked",
            "body": "500 left, enough for about 10 hours.\n\nExampleCharacter · Hunting: Example Prey",
            "fields": {},
            "occurred_at": "2026-12-29T08:32:00+13:00"
        })
    );

    let mut no_longer_used = example("supply-resolved-event.json")["data"].clone();
    no_longer_used.as_object_mut().unwrap().remove("body");
    no_longer_used["title"] = json!("✅ Example Trap is no longer used");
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
    for key in ["quote", "url", "needs_action"] {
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

/// The alert with this `body`.
fn with_body(body: Value) -> Value {
    let mut data = alert("a:food:1", "food", "open");
    data["body"] = body;
    data
}

#[test]
fn a_good_body_is_passed_on_and_the_fields_go_out_empty() {
    assert_eq!(MAX_BODY, 600);
    let lines = "\u{1f356} Example Food: 18 left\n\nRuns out soon. *not escaped* \u{1f480}";
    for body in ["a".repeat(600), "\u{1f356}".repeat(600), lines.to_owned()] {
        let event = built(&with_body(json!(body)));
        assert_eq!(event["body"], body);
        assert_eq!(event["fields"], json!({}));
        assert_eq!(event["title"], "Low food: 18 left");
        assert_eq!(event.as_object().unwrap().len(), 12);
    }
}

#[test]
fn a_body_that_cannot_be_used_leaves_out_only_itself() {
    let without = built(&alert("a:food:1", "food", "open"));
    for body in [
        json!("a".repeat(601)),
        json!("\u{1f356}".repeat(601)),
        json!(""),
        json!(" \n\t "),
        Value::Null,
        json!(7),
        json!(["a"]),
        json!({ "a": "b" }),
    ] {
        assert_eq!(built(&with_body(body.clone())), without, "{body}");
    }
}

#[test]
fn an_event_without_a_body_is_as_before_byte_for_byte() {
    let event = HubEvent::from_mod(&alert("a:food:1", "food", "open")).unwrap();
    assert_eq!(
        serde_json::to_string(&event).unwrap(),
        concat!(
            r#"{"v":1,"id":"a:food:1","service":"melvor-idle-2","kind":"combat.food_low","#,
            r#""severity":"warn","state":"open","#,
            r#""dedupe_key":"melvor-idle-2:ExampleCharacter:food","title":"Low food: 18 left","#,
            r#""fields":{"character":"ExampleCharacter","item_id":"MelvorBase:ExampleFood"},"#,
            r#""occurred_at":"2026-12-29T06:30:00+13:00","expires_in_seconds":7200}"#,
        )
    );
}

/// A control character takes six bytes as JSON.
#[test]
fn a_body_that_would_make_the_event_too_large_is_left_out() {
    let mut data = with_body(json!(format!("a{}", "\u{1}".repeat(599))));
    data["title"] = json!("a".repeat(600));
    let event = built(&data);
    assert!(event.get("body").is_none());
    assert_eq!(event["fields"]["character"], "ExampleCharacter");
}

#[test]
fn the_examples_with_a_body() {
    for (name, id, kind, severity, state, dedupe_key, title, body) in [
        (
            "food-low-event.json",
            "a1b2:food:1",
            "combat.food_low",
            "warn",
            "open",
            "melvor-idle-2:ExampleCharacter:food",
            "🍖 Example Food running low",
            "18 left, gone in about 25 minutes (6:55 am).\n\nExampleCharacter · Fighting: Example Enemy",
        ),
        (
            "food-out-event.json",
            "a1b2:food_out:3",
            "combat.food_out",
            "error",
            "open",
            "melvor-idle-2:ExampleCharacter:food_out",
            "🛑 No food left",
            "Health 310 of 420.\n\nExampleCharacter · Fighting: Example Enemy",
        ),
        (
            "food-resolved-event.json",
            "a1b2:food_out:4",
            "combat.food_out",
            "error",
            "resolved",
            "melvor-idle-2:ExampleCharacter:food_out",
            "✅ Example Food restocked",
            "500 left.\n\nExampleCharacter · Fighting: Example Enemy",
        ),
    ] {
        let data = &example(name)["data"];
        let mut expected = json!({
            "v": 1,
            "id": id,
            "service": "melvor-idle-2",
            "kind": kind,
            "severity": severity,
            "state": state,
            "dedupe_key": dedupe_key,
            "title": title,
            "body": body,
            "fields": {},
            "occurred_at": data["occurred_at"],
        });
        if state == "open" {
            expected["expires_in_seconds"] = json!(7200);
        }
        assert_eq!(built(data), expected, "{name}");
    }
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
