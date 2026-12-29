mod common;

use common::{CHARACTER, alert, snapshot};
use melvor_bridge::event::HubEvent;
use melvor_bridge::state::{Alert, State};
use serde_json::{Value, json};
use std::time::Duration;

const GONE: u64 = 300;

fn at(seconds: u64) -> Duration {
    Duration::from_secs(seconds)
}

fn state() -> State {
    // 2026-12-29T01:20:00Z
    State::new(at(GONE), Duration::from_millis(1_798_507_200_000))
}

fn passed(result: Alert) -> HubEvent {
    match result {
        Alert::PassOn(event) => *event,
        other => panic!("not passed on: {other:?}"),
    }
}

fn titles(events: &[HubEvent]) -> Vec<&str> {
    events.iter().map(|e| e.title.as_str()).collect()
}

fn snap(state: &mut State, connection: u64, now: u64, data: Value) -> Vec<HubEvent> {
    state.on_snapshot(connection, at(now), data).unwrap()
}

#[test]
fn the_same_id_is_taken_once_across_reconnects() {
    let mut state = state();
    let open = alert("a:food:1", "food", "open");
    let first = state.hello(at(0));
    assert_eq!(passed(state.alert(first, &open)).id, "a:food:1");
    state.ended(first, at(1));
    let second = state.hello(at(2));
    assert!(matches!(state.alert(second, &open), Alert::Repeated));
}

#[test]
fn a_resolved_never_seen_open_is_passed_on() {
    let mut state = state();
    let connection = state.hello(at(0));
    let resolved = alert("a:food:9", "food", "resolved");
    assert_eq!(passed(state.alert(connection, &resolved)).id, "a:food:9");
}

#[test]
fn an_open_alert_is_remembered_after_1024_others() {
    let mut state = state();
    let connection = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    let old = alert("a:x:0", "x", "resolved");
    passed(state.alert(connection, &open));
    passed(state.alert(connection, &old));
    for number in 1..=1024 {
        let other = alert(&format!("a:x:{number}"), "x", "resolved");
        passed(state.alert(connection, &other));
    }
    assert!(matches!(state.alert(connection, &open), Alert::Repeated));
    // One that is not open has been forgotten.
    passed(state.alert(connection, &old));
}

#[test]
fn an_id_that_is_not_open_is_remembered_for_1024_ids() {
    let mut state = state();
    let connection = state.hello(at(0));
    let mut death = alert("a:death:1", "x", "open");
    death["state"] = Value::Null;
    death["dedupe_key"] = Value::Null;
    let resolved = alert("a:food:2", "food", "resolved");
    let other = |number: u32| alert(&format!("a:x:{number}"), "x", "resolved");

    for first in [death, resolved] {
        passed(state.alert(connection, &first));
        for number in 1..1024 {
            state.alert(connection, &other(number));
        }
        assert!(matches!(state.alert(connection, &first), Alert::Repeated));
        state.alert(connection, &other(1024));
        passed(state.alert(connection, &first));
    }
}

#[test]
fn an_alert_the_mod_resolved_is_not_resolved_again() {
    let mut state = state();
    let connection = state.hello(at(0));
    passed(state.alert(connection, &alert("a:food:1", "food", "open")));
    passed(state.alert(connection, &alert("a:food:2", "food", "resolved")));
    state.ended(connection, at(1));
    assert!(state.tick(at(301)).is_empty());
}

#[test]
fn a_newer_alert_with_the_same_key_replaces_the_open_one() {
    let mut state = state();
    let first = state.hello(at(0));
    passed(state.alert(first, &alert("a:food:1", "food", "open")));
    let newer = alert("a:food:2", "food", "open");
    passed(state.alert(first, &newer));
    state.ended(first, at(1));
    assert_eq!(titles(&state.tick(at(301))), ["The game is gone"]);

    let second = state.hello(at(400));
    let again = passed(state.alert(second, &newer));
    assert_eq!(again.state.as_deref(), Some("open"));
    assert!(again.id.starts_with("bridge-"));
}

#[test]
fn gone_once_and_back_once() {
    let mut state = state();
    let connection = state.hello(at(0));
    assert_eq!(
        titles(&snap(&mut state, connection, 0, snapshot("t1"))),
        ["Melvor Idle 2 is running again"]
    );
    assert!(snap(&mut state, connection, 5, snapshot("t2")).is_empty());
    assert!(state.tick(at(304)).is_empty());
    let gone = state.tick(at(305));
    assert_eq!(
        serde_json::to_value(&gone).unwrap(),
        json!([{
            "v": 1,
            "id": "bridge-1798507200000:2",
            "service": "melvor-idle-2",
            "kind": "game.gone",
            "severity": "info",
            "state": "open",
            "dedupe_key": "melvor-idle-2:game",
            "title": "Melvor Idle 2 has stopped",
            "fields": { "character": CHARACTER },
            "occurred_at": "2026-12-29T01:25:05.000Z",
            "expires_in_seconds": 604800
        }])
    );
    assert!(state.tick(at(1000)).is_empty());

    // The same snapshot again is no sign of life.
    assert!(snap(&mut state, connection, 1001, snapshot("t2")).is_empty());
    assert!(state.tick(at(2000)).is_empty());

    let back = snap(&mut state, connection, 2001, snapshot("t3"));
    assert_eq!(titles(&back), ["Melvor Idle 2 is running again"]);
    assert_eq!(back[0].state.as_deref(), Some("resolved"));
    assert_eq!(back[0].expires_in_seconds, None);
    assert!(snap(&mut state, connection, 2006, snapshot("t4")).is_empty());
}

#[test]
fn the_same_taken_at_does_not_put_off_being_gone() {
    let mut state = state();
    let connection = state.hello(at(0));
    snap(&mut state, connection, 0, snapshot("t1"));
    snap(&mut state, connection, 200, snapshot("t1"));
    assert_eq!(state.snapshot().unwrap().1, at(200));
    assert_eq!(titles(&state.tick(at(300))), ["Melvor Idle 2 has stopped"]);
}

#[test]
fn not_gone_without_a_snapshot_or_with_a_null_one() {
    let mut state = state();
    assert!(state.tick(at(10_000)).is_empty());
    let connection = state.hello(at(10_000));
    let first = snap(&mut state, connection, 10_000, Value::Null);
    assert_eq!(titles(&first), ["Melvor Idle 2 is running again"]);
    assert!(first[0].fields.is_empty());
    assert!(state.tick(at(20_000)).is_empty());

    snap(&mut state, connection, 20_000, snapshot("t1"));
    snap(&mut state, connection, 20_005, Value::Null);
    state.ended(connection, at(20_006));
    assert!(state.tick(at(30_000)).is_empty());
}

#[test]
fn a_null_snapshot_resolves_gone() {
    let mut state = state();
    let connection = state.hello(at(0));
    snap(&mut state, connection, 0, snapshot("t1"));
    assert_eq!(state.tick(at(300)).len(), 1);
    let back = snap(&mut state, connection, 301, Value::Null);
    assert_eq!(titles(&back), ["Melvor Idle 2 is running again"]);
}

#[test]
fn a_shorter_drop_is_nothing() {
    let mut state = state();
    let first = state.hello(at(0));
    snap(&mut state, first, 0, snapshot("t1"));
    passed(state.alert(first, &alert("a:food:1", "food", "open")));
    state.ended(first, at(10));
    assert!(state.tick(at(299)).is_empty());
    let second = state.hello(at(299));
    assert!(snap(&mut state, second, 299, snapshot("t2")).is_empty());
    state.alert(second, &alert("a:food:1", "food", "open"));
    assert!(state.tick(at(400)).is_empty());
}

#[test]
fn a_snapshot_without_taken_at_is_nonsense() {
    let mut state = state();
    let connection = state.hello(at(0));
    for data in [json!({}), json!(1), json!({ "taken_at": 1 })] {
        assert!(state.on_snapshot(connection, at(0), data).is_none());
    }
    assert!(state.snapshot().is_none());
}

#[test]
fn what_was_left_open_is_resolved_and_can_open_again() {
    let mut state = state();
    let first = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    passed(state.alert(first, &open));
    state.ended(first, at(5));
    assert!(state.tick(at(304)).is_empty());
    let resolved = state.tick(at(305));
    assert_eq!(
        serde_json::to_value(&resolved).unwrap(),
        json!([{
            "v": 1,
            "id": "bridge-1798507200000:1",
            "service": "melvor-idle-2",
            "kind": "combat.food_low",
            "severity": "warn",
            "state": "resolved",
            "dedupe_key": "melvor-idle-2:ExampleCharacter:food",
            "title": "The game is gone",
            "fields": { "character": CHARACTER },
            "occurred_at": "2026-12-29T01:25:05.000Z"
        }])
    );
    assert!(state.tick(at(1000)).is_empty());

    let second = state.hello(at(1000));
    let again = passed(state.alert(second, &open));
    assert_eq!(again.id, "bridge-1798507200000:2");
    assert_eq!(again.state.as_deref(), Some("open"));
    assert_eq!(again.expires_in_seconds, Some(604800));
    assert!(matches!(state.alert(second, &open), Alert::Repeated));

    // And the same once more.
    state.ended(second, at(1001));
    assert_eq!(state.tick(at(1301)).len(), 1);
    let third = state.hello(at(1400));
    assert_eq!(
        passed(state.alert(third, &open)).id,
        "bridge-1798507200000:4"
    );
}

#[test]
fn a_connected_mods_alerts_are_its_own() {
    let mut state = state();
    let connection = state.hello(at(0));
    passed(state.alert(connection, &alert("a:food:1", "food", "open")));
    snap(&mut state, connection, 0, snapshot("t1"));
    // The game is frozen.
    assert_eq!(titles(&state.tick(at(5000))), ["Melvor Idle 2 has stopped"]);
}

#[test]
fn thirty_seconds_after_reconnecting() {
    let mut state = state();
    let first = state.hello(at(0));
    let food = alert("a:food:1", "food", "open");
    passed(state.alert(first, &food));
    passed(state.alert(first, &alert("a:bank:2", "bank", "open")));
    state.ended(first, at(10));

    let second = state.hello(at(20));
    assert!(matches!(state.alert(second, &food), Alert::Repeated));
    // One that opens now is not from before.
    passed(state.alert(second, &alert("a:idle:3", "idle", "open")));
    assert!(state.tick(at(49)).is_empty());
    let resolved = state.tick(at(50));
    assert_eq!(titles(&resolved), ["No longer reported"]);
    assert_eq!(
        resolved[0].dedupe_key.as_deref(),
        Some("melvor-idle-2:ExampleCharacter:bank")
    );
    assert!(state.tick(at(100)).is_empty());
}

#[test]
fn the_bridge_never_resolves_its_own_gone_alert() {
    let mut state = state();
    let first = state.hello(at(0));
    snap(&mut state, first, 0, snapshot("t1"));
    state.ended(first, at(1));
    assert_eq!(titles(&state.tick(at(300))), ["Melvor Idle 2 has stopped"]);
    assert!(state.tick(at(1000)).is_empty());
    let second = state.hello(at(1000));
    assert!(snap(&mut state, second, 1000, snapshot("t1")).is_empty());
    assert!(state.tick(at(1100)).is_empty());
}

#[test]
fn a_replaced_connection_is_not_heard() {
    let mut state = state();
    let first = state.hello(at(0));
    let second = state.hello(at(1));
    let open = alert("a:food:1", "food", "open");
    assert!(matches!(state.alert(first, &open), Alert::Stale));
    assert!(snap(&mut state, first, 2, snapshot("t1")).is_empty());
    assert!(state.snapshot().is_none());
    state.ended(first, at(3));
    passed(state.alert(second, &open));
    assert!(state.tick(at(10_000)).is_empty());
}

#[test]
fn a_long_character_name_is_left_out() {
    let mut state = state();
    let connection = state.hello(at(0));
    let long = json!({ "taken_at": "t1", "character": "a".repeat(201) });
    assert!(snap(&mut state, connection, 0, long)[0].fields.is_empty());
    let mut open = alert("a:food:1", "food", "open");
    open["fields"]["character"] = json!("a".repeat(201));
    passed(state.alert(connection, &open));
    state.ended(connection, at(1));
    let events = state.tick(at(400));
    assert!(events.iter().all(|event| event.fields.is_empty()));
}

#[test]
fn only_256_open_alerts_are_tracked() {
    let mut state = state();
    let connection = state.hello(at(0));
    for number in 0..300 {
        let open = alert(&format!("a:x:{number}"), &format!("n{number}"), "open");
        passed(state.alert(connection, &open));
    }
    state.ended(connection, at(1));
    assert_eq!(state.tick(at(301)).len(), 256);
}
