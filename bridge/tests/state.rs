mod common;

use common::{CHARACTER, alert, example, snapshot};
use melvor_bridge::event::HubEvent;
use melvor_bridge::state::{Alert, State};
use serde_json::{Value, json};
use std::collections::HashSet;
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
    assert_eq!(passed(state.alert(first, at(0), &open)).id, "a:food:1");
    state.ended(first, at(1));
    let second = state.hello(at(2));
    assert!(matches!(state.alert(second, at(2), &open), Alert::Repeated));
}

#[test]
fn a_resolved_never_seen_open_is_passed_on() {
    let mut state = state();
    let connection = state.hello(at(0));
    let resolved = alert("a:food:9", "food", "resolved");
    assert_eq!(
        passed(state.alert(connection, at(0), &resolved)).id,
        "a:food:9"
    );
}

#[test]
fn an_open_alert_is_remembered_after_1024_others() {
    let mut state = state();
    let connection = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    let old = alert("a:x:0", "x", "resolved");
    passed(state.alert(connection, at(0), &open));
    passed(state.alert(connection, at(0), &old));
    for number in 1..=1024 {
        let other = alert(&format!("a:x:{number}"), "x", "resolved");
        passed(state.alert(connection, at(0), &other));
    }
    assert!(matches!(
        state.alert(connection, at(0), &open),
        Alert::Repeated
    ));
    // One that is not open has been forgotten.
    passed(state.alert(connection, at(0), &old));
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
        passed(state.alert(connection, at(0), &first));
        for number in 1..1024 {
            state.alert(connection, at(0), &other(number));
        }
        assert!(matches!(
            state.alert(connection, at(0), &first),
            Alert::Repeated
        ));
        state.alert(connection, at(0), &other(1024));
        passed(state.alert(connection, at(0), &first));
    }
}

#[test]
fn an_alert_the_mod_resolved_is_not_resolved_again() {
    let mut state = state();
    let connection = state.hello(at(0));
    passed(state.alert(connection, at(0), &alert("a:food:1", "food", "open")));
    passed(state.alert(connection, at(0), &alert("a:food:2", "food", "resolved")));
    state.ended(connection, at(1));
    assert!(state.tick(at(301)).is_empty());
}

#[test]
fn a_newer_alert_with_the_same_key_replaces_the_open_one() {
    let mut state = state();
    let first = state.hello(at(0));
    passed(state.alert(first, at(0), &alert("a:food:1", "food", "open")));
    let newer = alert("a:food:2", "food", "open");
    passed(state.alert(first, at(0), &newer));
    state.ended(first, at(1));
    assert_eq!(titles(&state.tick(at(301))), ["\u{1f4a4} The game is gone"]);

    let second = state.hello(at(400));
    let again = passed(state.alert(second, at(400), &newer));
    assert_eq!(again.state.as_deref(), Some("open"));
    assert!(again.id.starts_with("bridge-"));
}

#[test]
fn gone_once_and_back_once() {
    let mut state = state();
    let connection = state.hello(at(0));
    assert_eq!(
        titles(&snap(&mut state, connection, 0, snapshot("t1"))),
        ["\u{1f3ae} Melvor Idle 2 is running again"]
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
            "title": "\u{1f4a4} Melvor Idle 2 has stopped",
            "body": CHARACTER,
            "fields": {},
            "occurred_at": "2026-12-29T01:25:05.000Z",
            "expires_in_seconds": 604800
        }])
    );
    assert!(state.tick(at(1000)).is_empty());

    // The same snapshot again is no sign of life.
    assert!(snap(&mut state, connection, 1001, snapshot("t2")).is_empty());
    assert!(state.tick(at(2000)).is_empty());

    let back = snap(&mut state, connection, 2001, snapshot("t3"));
    assert_eq!(titles(&back), ["\u{1f3ae} Melvor Idle 2 is running again"]);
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
    assert_eq!(
        titles(&state.tick(at(300))),
        ["\u{1f4a4} Melvor Idle 2 has stopped"]
    );
}

#[test]
fn not_gone_without_a_snapshot_or_with_a_null_one() {
    let mut state = state();
    assert!(state.tick(at(10_000)).is_empty());
    let connection = state.hello(at(10_000));
    let first = snap(&mut state, connection, 10_000, Value::Null);
    assert_eq!(titles(&first), ["\u{1f3ae} Melvor Idle 2 is running again"]);
    assert_eq!(first[0].body, None);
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
    assert_eq!(titles(&back), ["\u{1f3ae} Melvor Idle 2 is running again"]);
}

#[test]
fn a_shorter_drop_is_nothing() {
    let mut state = state();
    let first = state.hello(at(0));
    snap(&mut state, first, 0, snapshot("t1"));
    passed(state.alert(first, at(0), &alert("a:food:1", "food", "open")));
    state.ended(first, at(10));
    assert!(state.tick(at(299)).is_empty());
    let second = state.hello(at(299));
    assert!(snap(&mut state, second, 299, snapshot("t2")).is_empty());
    state.alert(second, at(299), &alert("a:food:1", "food", "open"));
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
    passed(state.alert(first, at(0), &open));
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
            "title": "\u{1f4a4} The game is gone",
            "body": CHARACTER,
            "fields": {},
            "occurred_at": "2026-12-29T01:25:05.000Z"
        }])
    );
    assert!(state.tick(at(1000)).is_empty());

    let second = state.hello(at(1000));
    let again = passed(state.alert(second, at(1000), &open));
    assert_eq!(again.id, "bridge-1798507200000:2");
    assert_eq!(again.state.as_deref(), Some("open"));
    assert_eq!(again.expires_in_seconds, Some(7200));
    assert!(matches!(
        state.alert(second, at(1000), &open),
        Alert::Repeated
    ));

    // And the same once more.
    state.ended(second, at(1001));
    assert_eq!(state.tick(at(1301)).len(), 1);
    let third = state.hello(at(1400));
    assert_eq!(
        passed(state.alert(third, at(1400), &open)).id,
        "bridge-1798507200000:4"
    );
}

#[test]
fn a_connected_mods_alerts_are_its_own() {
    let mut state = state();
    let connection = state.hello(at(0));
    passed(state.alert(connection, at(0), &alert("a:food:1", "food", "open")));
    snap(&mut state, connection, 0, snapshot("t1"));
    // The game is frozen.
    assert_eq!(
        titles(&state.tick(at(5000))),
        ["\u{1f4a4} Melvor Idle 2 has stopped"]
    );
}

#[test]
fn thirty_seconds_after_reconnecting() {
    let mut state = state();
    let first = state.hello(at(0));
    let food = alert("a:food:1", "food", "open");
    passed(state.alert(first, at(0), &food));
    passed(state.alert(first, at(0), &alert("a:bank:2", "bank", "open")));
    state.ended(first, at(10));

    let second = state.hello(at(20));
    assert!(matches!(
        state.alert(second, at(20), &food),
        Alert::Repeated
    ));
    // One that opens now is not from before.
    passed(state.alert(second, at(20), &alert("a:idle:3", "idle", "open")));
    assert!(state.tick(at(49)).is_empty());
    let resolved = state.tick(at(50));
    assert_eq!(titles(&resolved), ["\u{2705} No longer reported"]);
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
    assert_eq!(
        titles(&state.tick(at(300))),
        ["\u{1f4a4} Melvor Idle 2 has stopped"]
    );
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
    assert!(matches!(state.alert(first, at(1), &open), Alert::Stale));
    assert!(snap(&mut state, first, 2, snapshot("t1")).is_empty());
    assert!(state.snapshot().is_none());
    state.ended(first, at(3));
    passed(state.alert(second, at(3), &open));
    assert!(state.tick(at(10_000)).is_empty());
}

#[test]
fn a_long_character_name_is_cut_to_50_characters() {
    let mut state = state();
    let connection = state.hello(at(0));
    let long = json!({ "taken_at": "t1", "character": "a".repeat(201) });
    let first = snap(&mut state, connection, 0, long);
    assert_eq!(first[0].body, Some("a".repeat(50)));
    let mut open = alert("a:food:1", "food", "open");
    open["fields"]["character"] = json!("a".repeat(201));
    passed(state.alert(connection, at(0), &open));
    state.ended(connection, at(1));
    let events = state.tick(at(400));
    assert_eq!(events.len(), 2);
    for event in events {
        assert!(event.body.unwrap().ends_with(&"a".repeat(50)));
        assert!(event.fields.is_empty());
    }
}

/// A snapshot of hunting.
fn hunting(taken_at: &str, character: &str, skill: &str, target: &str) -> Value {
    json!({
        "taken_at": taken_at,
        "character": character,
        "action": {
            "skill_id": "MelvorBase:Hunting",
            "target": target,
            "skills": [{ "id": "MelvorBase:Hunting", "name": skill, "level": 81 }],
        },
    })
}

/// Title and body of each, and that no field is left.
fn told(events: &[HubEvent]) -> Vec<(&str, Option<&str>)> {
    assert!(events.iter().all(|event| event.fields.is_empty()));
    events
        .iter()
        .map(|e| (e.title.as_str(), e.body.as_deref()))
        .collect()
}

const STOPPED: &str = "\u{1f4a4} Melvor Idle 2 has stopped";
const RUNNING: &str = "\u{1f3ae} Melvor Idle 2 is running again";
const WENT: &str = "\u{1f4a4} The game is gone";
const UNREPORTED: &str = "\u{2705} No longer reported";

/// `game.gone` opening and resolving, `away` seconds after the last fresh snapshot.
fn gone_and_back(gone_after: u64, first: Value, away: u64) -> (HubEvent, HubEvent) {
    let mut state = State::new(at(gone_after), Duration::from_millis(1_798_507_200_000));
    let connection = state.hello(at(0));
    let mut second = first.clone();
    second["taken_at"] = json!("later");
    snap(&mut state, connection, 10, first);
    let mut gone = state.tick(at(10 + gone_after));
    let mut back = snap(&mut state, connection, 10 + away, second);
    assert_eq!((gone.len(), back.len()), (1, 1));
    (gone.remove(0), back.remove(0))
}

#[test]
fn game_gone_says_the_last_activity_and_how_long_it_was_away() {
    let data = hunting("t1", CHARACTER, "Hunting", "Wild Wolf");
    let (gone, back) = gone_and_back(GONE, data, 4800);
    assert_eq!(
        told(&[gone, back]),
        [
            (
                STOPPED,
                Some("Last activity: Hunting, Wild Wolf, level 81\n\nExampleCharacter")
            ),
            (
                RUNNING,
                Some("Away for 1 hour 20 minutes.\n\nExampleCharacter")
            ),
        ]
    );
}

#[test]
fn what_is_not_known_leaves_out_its_line() {
    let mut nameless = hunting("t1", CHARACTER, "Hunting", "Wild Wolf");
    nameless.as_object_mut().unwrap().remove("character");
    let (gone, back) = gone_and_back(GONE, nameless, 300);
    assert_eq!(
        told(&[gone, back]),
        [
            (STOPPED, Some("Last activity: Hunting, Wild Wolf, level 81")),
            (RUNNING, Some("Away for 5 minutes.")),
        ]
    );
    let (gone, back) = gone_and_back(GONE, json!({ "taken_at": "t1" }), 300);
    assert_eq!(
        told(&[gone, back]),
        [(STOPPED, None), (RUNNING, Some("Away for 5 minutes."))]
    );

    // After a start the time away is not known.
    for (data, body) in [
        (snapshot("t1"), Some(CHARACTER)),
        (json!({ "taken_at": "t1" }), None),
    ] {
        let mut state = state();
        let connection = state.hello(at(0));
        let first = snap(&mut state, connection, 5000, data);
        assert_eq!(told(&first), [(RUNNING, body)]);
    }

    // Nor are the names of the bridge's resolving.
    let mut state = state();
    let connection = state.hello(at(0));
    let mut open = alert("a:food:1", "food", "open");
    open["fields"] = json!({});
    passed(state.alert(connection, at(0), &open));
    state.ended(connection, at(1));
    assert_eq!(told(&state.tick(at(301))), [(WENT, None)]);
}

#[test]
fn away_for_at_most_two_units() {
    for (gone_after, away, words) in [
        (60, 60, "1 minute"),
        (GONE, 3540, "59 minutes"),
        (GONE, 3600, "1 hour"),
        (GONE, 3659, "1 hour"),
        (GONE, 4800, "1 hour 20 minutes"),
        (GONE, 86_400, "1 day"),
        (GONE, 86_460, "1 day"),
        (GONE, 90_000, "1 day 1 hour"),
        (GONE, 180_000, "2 days 2 hours"),
    ] {
        let (_, back) = gone_and_back(gone_after, snapshot("t1"), away);
        let body = format!("Away for {words}.\n\n{CHARACTER}");
        assert_eq!(back.body, Some(body));
    }
}

#[test]
fn a_null_snapshot_that_ends_the_gap_names_the_kept_character() {
    let mut state = state();
    let connection = state.hello(at(0));
    snap(&mut state, connection, 0, snapshot("t1"));
    state.tick(at(300));
    let back = snap(&mut state, connection, 600, Value::Null);
    assert_eq!(
        told(&back),
        [(RUNNING, Some("Away for 10 minutes.\n\nExampleCharacter"))]
    );
}

#[test]
fn hostile_names_are_cleaned_and_get_no_backslash() {
    const HOSTILE: &str = " *a*\r\n<t:1:R>[b](c)\u{202e}\u{2066} ";
    const CUT: &str = "*a*<t:1:R>[b](c)";
    let data = hunting("t1", HOSTILE, HOSTILE, HOSTILE);
    let (gone, back) = gone_and_back(GONE, data, 300);
    let stopped = format!("Last activity: {CUT}, {CUT}, level 81\n\n{CUT}");
    let running = format!("Away for 5 minutes.\n\n{CUT}");
    assert_eq!(
        told(&[gone, back]),
        [
            (STOPPED, Some(stopped.as_str())),
            (RUNNING, Some(running.as_str()))
        ]
    );

    let mut state = state();
    let first = state.hello(at(0));
    let mut open = alert("a:food:1", "food", "open");
    open["fields"]["character"] = json!(HOSTILE);
    open["body"] = json!("text");
    passed(state.alert(first, at(0), &open));
    state.hello(at(1));
    assert_eq!(told(&state.tick(at(31))), [(UNREPORTED, Some(CUT))]);
}

/// An open alert with a `body`.
fn worded(id: &str, body: &str) -> Value {
    let mut data = alert(id, "food", "open");
    data["body"] = json!(body);
    data
}

#[test]
fn an_alert_keeps_its_body_and_the_bridges_resolving_names_the_character() {
    let mut state = state();
    let first = state.hello(at(0));
    let open = worded("a:food:1", "18 left");
    assert_eq!(
        passed(state.alert(first, at(0), &open)).body.as_deref(),
        Some("18 left")
    );
    let renewed = state.renewal(at(1200)).unwrap();
    assert_eq!(renewed.body.as_deref(), Some("18 left"));
    assert!(renewed.fields.is_empty());

    let worse = passed(state.alert(first, at(1300), &worded("a:food:2", "None left")));
    assert_eq!(worse.body.as_deref(), Some("None left"));
    assert_eq!(
        state.renewal(at(2500)).unwrap().body.as_deref(),
        Some("None left")
    );

    state.ended(first, at(2501));
    assert_eq!(told(&state.tick(at(2801))), [(WENT, Some(CHARACTER))]);

    // Sent again after the bridge resolved it.
    let second = state.hello(at(2900));
    let again = passed(state.alert(second, at(2900), &worded("a:food:2", "None left")));
    assert_eq!(again.body.as_deref(), Some("None left"));
    assert!(again.id.starts_with("bridge-"));

    // Not sent again after the next connection.
    state.hello(at(3000));
    assert_eq!(told(&state.tick(at(3030))), [(UNREPORTED, Some(CHARACTER))]);
}

#[test]
fn a_repeat_after_a_restart_keeps_its_body() {
    let mut state = state();
    let connection = state.hello(at(0));
    let open = worded("a:food:1", "18 left");
    let again = passed(state.alert(connection, at(0), &open));
    assert_eq!(again.body.as_deref(), Some("18 left"));
    assert!(matches!(
        state.alert(connection, at(1), &open),
        Alert::Repeated
    ));
    let renewed = state.renewal(at(1200)).unwrap();
    assert_eq!(without_id(&renewed), without_id(&again));
}

#[test]
fn only_256_open_alerts_are_tracked() {
    let mut state = state();
    let connection = state.hello(at(0));
    for number in 0..300 {
        let open = alert(&format!("a:x:{number}"), &format!("n{number}"), "open");
        passed(state.alert(connection, at(0), &open));
    }
    state.ended(connection, at(1));
    assert_eq!(state.tick(at(301)).len(), 256);
}

/// Events with the second at which each came.
type Timed = Vec<(u64, HubEvent)>;

/// Calls `tick` and then `renewal` for each second from `from` to `to`, as the bridge does. The result is
/// what each gave.
fn run(state: &mut State, from: u64, to: u64) -> (Timed, Timed) {
    let (mut ticked, mut renewed) = (Vec::new(), Vec::new());
    for now in from..=to {
        ticked.extend(state.tick(at(now)).into_iter().map(|event| (now, event)));
        renewed.extend(state.renewal(at(now)).map(|event| (now, event)));
    }
    (ticked, renewed)
}

fn times(events: &[(u64, HubEvent)]) -> Vec<u64> {
    events.iter().map(|(now, _)| *now).collect()
}

/// The last part of each key, which tells the alerts apart.
fn names(events: &[(u64, HubEvent)]) -> Vec<&str> {
    let keys = events.iter().filter_map(|(_, e)| e.dedupe_key.as_deref());
    keys.filter_map(|key| key.rsplit(':').next()).collect()
}

fn without_id(event: &HubEvent) -> Value {
    let mut value = serde_json::to_value(event).unwrap();
    value.as_object_mut().unwrap().remove("id");
    value
}

#[test]
fn an_open_alert_is_renewed_every_20_minutes() {
    let mut state = state();
    let connection = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    let first = passed(state.alert(connection, at(0), &open));
    assert_eq!(first.expires_in_seconds, Some(7200));

    let (ticked, renewed) = run(&mut state, 1, 65 * 60);
    assert!(ticked.is_empty());
    assert_eq!(times(&renewed), [1200, 2400, 3600]);
    let mut ids = vec![first.id.clone()];
    for (_, event) in &renewed {
        assert!(!ids.contains(&event.id), "{}", event.id);
        ids.push(event.id.clone());
        assert_eq!(without_id(event), without_id(&first));
    }
}

#[test]
fn what_the_mod_resolved_is_not_renewed() {
    let mut state = state();
    let connection = state.hello(at(0));
    for name in ["food", "bank"] {
        let open = alert(&format!("a:{name}:1"), name, "open");
        passed(state.alert(connection, at(0), &open));
    }
    let resolved = alert("a:food:2", "food", "resolved");
    passed(state.alert(connection, at(10), &resolved));
    let (_, renewed) = run(&mut state, 11, 3600);
    assert_eq!(names(&renewed), ["bank", "bank", "bank"]);
}

#[test]
fn what_is_no_longer_reported_is_not_renewed() {
    let mut state = state();
    let first = state.hello(at(0));
    let bank = alert("a:bank:1", "bank", "open");
    passed(state.alert(first, at(0), &alert("a:food:1", "food", "open")));
    passed(state.alert(first, at(0), &bank));
    state.ended(first, at(10));
    let second = state.hello(at(20));
    assert!(matches!(
        state.alert(second, at(20), &bank),
        Alert::Repeated
    ));
    let (ticked, renewed) = run(&mut state, 21, 3600);
    assert_eq!(ticked.len(), 1);
    assert_eq!(ticked[0].1.title, "\u{2705} No longer reported");
    assert_eq!(names(&renewed), ["bank", "bank", "bank"]);
}

#[test]
fn what_was_resolved_as_the_game_went_is_not_renewed() {
    let mut state = state();
    let first = state.hello(at(0));
    passed(state.alert(first, at(0), &alert("a:food:1", "food", "open")));
    state.ended(first, at(10));
    let (ticked, renewed) = run(&mut state, 11, 400);
    assert_eq!(ticked.len(), 1);
    assert_eq!(ticked[0].1.title, "\u{1f4a4} The game is gone");
    assert!(renewed.is_empty());

    // One that opens afterwards shows that renewals still come.
    let second = state.hello(at(400));
    passed(state.alert(second, at(400), &alert("a:bank:1", "bank", "open")));
    let (_, renewed) = run(&mut state, 401, 4000);
    assert_eq!(names(&renewed), ["bank", "bank", "bank"]);
}

#[test]
fn game_gone_keeps_seven_days_and_is_not_renewed() {
    let mut state = state();
    let connection = state.hello(at(0));
    snap(&mut state, connection, 0, snapshot("t1"));
    passed(state.alert(connection, at(0), &alert("a:food:1", "food", "open")));
    // The game is frozen.
    let (ticked, renewed) = run(&mut state, 1, 4 * 3600);
    assert_eq!(ticked.len(), 1);
    assert_eq!(ticked[0].1.kind, "game.gone");
    assert_eq!(ticked[0].1.expires_in_seconds, Some(604800));
    assert_eq!(names(&renewed), ["food"; 12]);
}

#[test]
fn a_worse_one_is_renewed_as_it_is_now() {
    let mut state = state();
    let connection = state.hello(at(0));
    passed(state.alert(connection, at(0), &alert("a:food:1", "food", "open")));
    assert!(run(&mut state, 1, 600).1.is_empty());
    let mut worse = alert("a:food:2", "food", "open");
    worse["severity"] = json!("error");
    worse["title"] = json!("No food left");
    let worse = passed(state.alert(connection, at(600), &worse));

    let (_, renewed) = run(&mut state, 601, 1800);
    assert_eq!(times(&renewed), [1800]);
    assert_eq!(renewed[0].1.severity, "error");
    assert_eq!(renewed[0].1.title, "No food left");
    assert_eq!(without_id(&renewed[0].1), without_id(&worse));
}

#[test]
fn a_repeat_that_is_not_passed_on_does_not_put_off_the_renewal() {
    let mut state = state();
    let first = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    passed(state.alert(first, at(0), &open));
    state.ended(first, at(890));
    let second = state.hello(at(900));
    assert!(matches!(
        state.alert(second, at(900), &open),
        Alert::Repeated
    ));
    let (_, renewed) = run(&mut state, 900, 1200);
    assert_eq!(times(&renewed), [1200]);
}

#[test]
fn after_a_restart_the_repeat_is_passed_on_and_then_renewed() {
    let open = alert("a:food:1", "food", "open");
    let mut before = state();
    let connection = before.hello(at(0));
    passed(before.alert(connection, at(0), &open));

    let mut after = State::new(at(GONE), Duration::from_millis(1_798_510_000_000));
    let connection = after.hello(at(5));
    assert_eq!(passed(after.alert(connection, at(5), &open)).id, "a:food:1");
    let (_, renewed) = run(&mut after, 6, 1500);
    assert_eq!(times(&renewed), [1205]);
    assert_eq!(renewed[0].1.id, "bridge-1798510000000:1");
}

#[test]
fn renewals_leave_the_mods_ids_as_they_were() {
    let mut state = state();
    let connection = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    passed(state.alert(connection, at(0), &open));
    assert_eq!(run(&mut state, 1, 3600).1.len(), 3);
    assert!(matches!(
        state.alert(connection, at(3600), &open),
        Alert::Repeated
    ));
    let resolved = alert("a:food:2", "food", "resolved");
    assert_eq!(
        passed(state.alert(connection, at(3601), &resolved)).id,
        "a:food:2"
    );
}

#[test]
fn one_sent_again_after_the_bridge_resolved_it_is_renewed() {
    let mut state = state();
    let first = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    passed(state.alert(first, at(0), &open));
    state.ended(first, at(1));
    assert_eq!(state.tick(at(301)).len(), 1);
    let second = state.hello(at(400));
    let again = passed(state.alert(second, at(400), &open));

    let (_, renewed) = run(&mut state, 401, 1600);
    assert_eq!(times(&renewed), [1600]);
    assert_ne!(renewed[0].1.id, again.id);
    assert_eq!(without_id(&renewed[0].1), without_id(&again));
    assert!(matches!(
        state.alert(second, at(1600), &open),
        Alert::Repeated
    ));
}

#[test]
fn a_renewal_does_not_replace_the_id_kept_for_the_open_alert() {
    let mut state = state();
    let first = state.hello(at(0));
    let open = alert("a:food:1", "food", "open");
    passed(state.alert(first, at(0), &open));
    assert!(state.renewal(at(1200)).is_some());
    state.ended(first, at(1201));
    assert_eq!(state.tick(at(1501)).len(), 1);

    let second = state.hello(at(1600));
    let again = passed(state.alert(second, at(1600), &open));
    assert_eq!(again.state.as_deref(), Some("open"));
    assert!(again.id.starts_with("bridge-"));
}

#[test]
fn renewals_take_no_room_among_the_mods_ids() {
    let mut state = state();
    let connection = state.hello(at(0));
    let mut death = alert("a:death:1", "x", "open");
    death["state"] = Value::Null;
    death["dedupe_key"] = Value::Null;
    passed(state.alert(connection, at(0), &death));
    passed(state.alert(connection, at(0), &alert("a:food:1", "food", "open")));

    // More than the 1024 ids that are remembered.
    for number in 1..=1025 {
        assert!(state.renewal(at(number * 1200)).is_some());
    }
    assert!(matches!(
        state.alert(connection, at(1025 * 1200), &death),
        Alert::Repeated
    ));
}

#[test]
fn many_due_at_once_are_renewed_one_for_each_tick() {
    let mut state = state();
    let connection = state.hello(at(0));
    for number in 0..30 {
        let open = alert(&format!("a:x:{number}"), &format!("n{number}"), "open");
        passed(state.alert(connection, at(0), &open));
    }
    let keys: HashSet<String> = (0..30)
        .map(|tick| state.renewal(at(1200 + tick)).unwrap())
        .map(|event| event.dedupe_key.unwrap())
        .collect();
    assert_eq!(keys.len(), 30);
    assert!(state.renewal(at(1230)).is_none());
}

#[test]
fn the_one_due_longest_is_renewed_first() {
    let mut state = state();
    let connection = state.hello(at(0));
    passed(state.alert(connection, at(0), &alert("a:food:1", "food", "open")));
    passed(state.alert(connection, at(600), &alert("a:bank:1", "bank", "open")));
    let name = |event: Option<HubEvent>| event.unwrap().dedupe_key.unwrap();
    assert!(name(state.renewal(at(1200))).ends_with(":food"));
    assert!(name(state.renewal(at(2400))).ends_with(":bank"));
    assert!(name(state.renewal(at(2400))).ends_with(":food"));
}

#[test]
fn a_time_before_the_alert_was_passed_on_renews_nothing() {
    let mut state = state();
    let connection = state.hello(at(0));
    passed(state.alert(connection, at(2), &alert("a:food:1", "food", "open")));
    assert!(state.renewal(at(1)).is_none());
    assert!(state.renewal(at(1201)).is_none());
    assert!(state.renewal(at(1202)).is_some());
}

#[test]
fn the_supply_example_is_renewed_until_it_is_resolved() {
    let mut state = state();
    let connection = state.hello(at(0));
    let low = example("supply-low-event.json")["data"].clone();
    let first = passed(state.alert(connection, at(0), &low));
    passed(state.alert(connection, at(0), &alert("a:food:1", "food", "open")));

    let (_, renewed) = run(&mut state, 1, 1201);
    assert_eq!(names(&renewed), ["supply", "food"]);
    assert_eq!(renewed[0].1.title, first.title);
    assert_eq!(renewed[0].1.fields, first.fields);

    let resolved = example("supply-resolved-event.json")["data"].clone();
    passed(state.alert(connection, at(1300), &resolved));
    let (_, renewed) = run(&mut state, 1300, 4000);
    assert_eq!(names(&renewed), ["food", "food"]);
}
