//! The text of `/status`, from made-up snapshots and made-up time.

mod common;

use common::example;
use melvor_bridge::players::Newest;
use melvor_bridge::status::{MAX_DESCRIPTION, fit, text};
use serde_json::{Value, json};
use std::time::Duration;

const ARRIVED: Duration = Duration::from_secs(1000);

fn data() -> Value {
    example("snapshot.json")["data"].clone()
}

fn newest(data: Value) -> Newest {
    let fresh_at = (!data.is_null()).then_some(ARRIVED);
    Newest {
        data,
        arrived: ARRIVED,
        fresh_at,
    }
}

/// Connected, `age` after the snapshot came.
fn after(data: Value, age: u64) -> String {
    let now = ARRIVED + Duration::from_secs(age);
    text(Some(&newest(data)), true, now)
}

fn show(data: Value) -> String {
    after(data, 3)
}

/// The line that starts with `start`, if there is one.
fn line(text: &str, start: &str) -> Option<String> {
    text.lines()
        .find(|line| line.starts_with(start))
        .map(str::to_owned)
}

const FULL: &str = "\
**ExampleCharacter**
Doing: Example Enemy
**Example Skill**: level 62, 67% to the next, 36,000 XP an hour, next level <t:1798479601:R>
**Example Mastered Skill**: level 99, 12,000 XP an hour
Health: 310 of 420
Food: ExampleFood, 18 left, runs out <t:1798480801:R>
Ammo: ExampleArrows, 640 left, runs out <t:1798481401:R>
Rune: ExampleAirRune, 2,000 left, runs out <t:1798480201:R>
Farming: 2 ready, 4 growing, 0 empty, next ready <t:1798481400:R>
Bank: 180 of 200
Updated 3 seconds ago.";

#[test]
fn the_example_in_full() {
    assert_eq!(show(data()), FULL);
}

#[test]
fn idle_and_ranching() {
    let mut data = data();
    data["action"] = Value::Null;
    data["combat"] = Value::Null;
    data["ranching"]["needs_attention"] = json!(true);
    assert_eq!(
        text(
            Some(&newest(data)),
            false,
            ARRIVED + Duration::from_secs(720)
        ),
        "\
No news from the game for 12 minutes. This is the last it sent.
**ExampleCharacter**
Nothing is running.
Farming: 2 ready, 4 growing, 0 empty, next ready <t:1798481400:R>
Ranching: needs attention
Bank: 180 of 200
Updated 12 minutes ago."
    );
}

#[test]
fn at_the_cap_without_a_rate_and_without_skills() {
    let mut capped = data();
    capped["action"]["skills"][1]["xp_per_hour"] = Value::Null;
    // At the cap the time is not shown, whatever it says.
    capped["action"]["skills"][1]["next_level_at"] = json!("2026-12-29T06:40:01Z");
    assert_eq!(
        line(&show(capped), "**Example Mastered").unwrap(),
        "**Example Mastered Skill**: level 99"
    );

    let mut slow = data();
    slow["action"]["skills"][0]["xp_per_hour"] = Value::Null;
    slow["action"]["skills"][0]["next_level_at"] = Value::Null;
    assert_eq!(
        line(&show(slow), "**Example Skill").unwrap(),
        "**Example Skill**: level 62, 67% to the next"
    );

    for skills in [Value::Null, json!([])] {
        let mut data = data();
        data["action"]["skills"] = skills;
        let text = show(data);
        assert!(!text.contains("level"));
        assert!(line(&text, "Doing: ").is_some());
    }
}

#[test]
fn at_most_10_skills_in_their_order() {
    let skills = |count: u64| {
        let mut data = data();
        let list: Vec<Value> = (1..=count)
            .map(|n| json!({ "name": format!("Skill{n}"), "level": n }))
            .collect();
        data["action"]["skills"] = json!(list);
        show(data)
    };
    let twelve = skills(12);
    let shown: Vec<&str> = twelve
        .lines()
        .filter(|l| l.starts_with("**Skill"))
        .collect();
    assert_eq!(shown.len(), 10);
    assert_eq!(shown[0], "**Skill1**: level 1");
    assert_eq!(shown[9], "**Skill10**: level 10");
    assert!(twelve.contains("\nand 2 more skills\n"));
    assert!(skills(11).contains("\nand 1 more skill\n"));
    assert!(!skills(10).contains("more skill"));
}

#[test]
fn null_and_missing_snapshots() {
    let null = newest(Value::Null);
    assert_eq!(
        text(Some(&null), true, ARRIVED),
        "The game is running, but no character is open."
    );
    assert_eq!(
        text(Some(&null), false, ARRIVED),
        "The game is not connected."
    );
    for connected in [true, false] {
        assert_eq!(
            text(None, connected, ARRIVED),
            "Nothing has come from the game since the bridge started."
        );
    }
}

#[test]
fn fresh_for_30_seconds_while_connected() {
    let fresh = after(data(), 30);
    assert!(!fresh.contains("No news"));
    assert!(fresh.ends_with("Updated 30 seconds ago."));
    assert!(after(data(), 31).starts_with(
        "No news from the game for 31 seconds. This is the last it sent.\n**ExampleCharacter**"
    ));
    let away = text(Some(&newest(data())), false, ARRIVED);
    assert!(away.starts_with("No news from the game for less than a second."));
    for (age, words) in [
        (1, "1 second"),
        (59, "59 seconds"),
        (60, "1 minute"),
        (3599, "59 minutes"),
        (3600, "1 hour"),
        (86399, "23 hours"),
        (86400, "1 day"),
        (864_000, "10 days"),
    ] {
        assert!(after(data(), age).ends_with(&format!("Updated {words} ago.")));
    }
}

/// The age is by `fresh_at`, not by when the last one of any kind arrived.
#[test]
fn the_age_is_of_the_last_fresh_one() {
    let mut newest = newest(data());
    newest.arrived = ARRIVED + Duration::from_secs(600);
    let text = text(Some(&newest), true, ARRIVED + Duration::from_secs(600));
    assert!(text.ends_with("Updated 10 minutes ago."));
}

#[test]
fn health_is_rounded_down() {
    let mut data = data();
    data["combat"]["hp"] = json!(309.9);
    data["combat"]["max_hp"] = json!(1420.5);
    assert_eq!(line(&show(data), "Health").unwrap(), "Health: 309 of 1,420");
}

#[test]
fn names_are_only_shown() {
    let long = "x".repeat(300);
    let cases = [
        ("@everyone", "\\@everyone".to_owned()),
        ("<@1>", "\\<\\@1\\>".to_owned()),
        (
            "[a](http://b.example)",
            "\\[a\\]\\(http\\:\\/\\/b\\.example\\)".to_owned(),
        ),
        ("`code`", "\\`code\\`".to_owned()),
        ("<t:1:R>", "\\<t\\:1\\:R\\>".to_owned()),
        ("one\r\ntwo\u{2028}three\u{202e}", "onetwothree".to_owned()),
        (
            "  Bob's Axe, (old)-*1*  ",
            "Bob's Axe, \\(old\\)\\-\\*1\\*".to_owned(),
        ),
        (
            "a\u{2066}b\u{2067}c\u{2068}d\u{2069}e\u{061c}\u{200e}\u{200f}\u{202a}f",
            "abcdef".to_owned(),
        ),
        (long.as_str(), "x".repeat(50)),
    ];
    for (name, safe) in cases {
        let mut data = data();
        data["character"] = json!(name);
        data["action"]["target"] = json!(name);
        data["action"]["skills"][0]["name"] = json!(name);
        data["combat"]["food"]["id"] = json!(format!("MelvorBase:{name}"));
        let text = show(data);
        assert_eq!(text.lines().next().unwrap(), format!("**{safe}**"));
        assert_eq!(line(&text, "Doing").unwrap(), format!("Doing: {safe}"));
        assert!(text.contains(&format!("\n**{safe}**: level 62")));
        assert!(
            line(&text, "Food")
                .unwrap()
                .starts_with(&format!("Food: {safe}, 18"))
        );
    }
    let mut nothing = data();
    nothing["character"] = json!("\n \u{7}");
    assert!(show(nothing).starts_with("Doing: "));
}

/// The JSON pointer of every value under `value`.
fn pointers(value: &Value, at: &str, found: &mut Vec<String>) {
    let children: Vec<(String, &Value)> = match value {
        Value::Object(map) => map.iter().map(|(k, v)| (k.clone(), v)).collect(),
        Value::Array(list) => list
            .iter()
            .enumerate()
            .map(|(i, v)| (i.to_string(), v))
            .collect(),
        _ => Vec::new(),
    };
    for (key, child) in children {
        let pointer = format!("{at}/{key}");
        pointers(child, &pointer, found);
        found.push(pointer);
    }
}

#[test]
fn every_value_missing_or_absurd() {
    let mut all = Vec::new();
    pointers(&data(), "", &mut all);
    let absurd = [
        Value::Null,
        json!(true),
        json!("nonsense"),
        json!(""),
        json!([]),
        json!([1, null, "a"]),
        json!({}),
        json!(-1),
        json!(i64::MIN),
        json!(u64::MAX),
        json!(1.0e308),
        json!(-1.0e308),
        json!(1_000_000_000_000_000_u64),
    ];
    for pointer in &all {
        let (parent, key) = pointer.rsplit_once('/').unwrap();
        let mut missing = data();
        if let Some(Value::Object(map)) = missing.pointer_mut(parent) {
            map.remove(key);
            assert!(show(missing).ends_with("Updated 3 seconds ago."));
        }
        for value in &absurd {
            let mut data = data();
            *data.pointer_mut(pointer).unwrap() = value.clone();
            let text = show(data);
            assert!(
                text.ends_with("Updated 3 seconds ago."),
                "{pointer} {value}"
            );
            // Numbers are shown with separators, which would hide one from the search.
            let plain = text.replace(',', "");
            for shown in ["18446744", "9223372", "1000000000000000", "-1"] {
                assert!(!plain.contains(shown), "{pointer} {value}: {text}");
            }
        }
    }
    for data in [json!({}), json!("nonsense"), json!(7), json!([1])] {
        assert_eq!(show(data), "Updated 3 seconds ago.");
    }
}

#[test]
fn an_absurd_health_leaves_out_the_line() {
    for key in ["hp", "max_hp"] {
        for value in [json!(1.0e308), json!(1_000_000_000_000_000_u64)] {
            let mut data = data();
            data["combat"][key] = value.clone();
            assert_eq!(line(&show(data), "Health"), None, "{key} {value}");
        }
    }
}

/// The cap is both XP values null, not one of them.
#[test]
fn one_null_xp_value_is_not_the_cap() {
    for key in ["xp_into_level", "xp_to_next_level"] {
        let mut data = data();
        data["action"]["skills"][0][key] = Value::Null;
        assert_eq!(
            line(&show(data), "**Example Skill").unwrap(),
            "**Example Skill**: level 62, 36,000 XP an hour, next level <t:1798479601:R>",
            "{key}"
        );
    }
}

#[test]
fn a_time_of_more_than_64_bytes_is_left_out() {
    // The fraction's digits make up the length, and `humantime` takes any number of them.
    for (digits, read) in [(43, true), (44, false)] {
        let time = format!("2026-12-28T17:30:01.{}Z", "1".repeat(digits));
        assert_eq!(time.len(), digits + 21);
        let mut data = data();
        data["farming"]["next_ready_at"] = json!(time);
        let farming = line(&show(data), "Farming").unwrap();
        assert_eq!(farming.contains("<t:1798479001:R>"), read, "{time}");
    }
}

#[test]
fn a_line_without_its_values_is_left_out() {
    for (pointer, value, gone) in [
        ("/character", json!(1), "**ExampleCharacter**"),
        ("/action/target", Value::Null, "Doing"),
        ("/action/skills/0/name", json!(1), "**Example Skill"),
        ("/action/skills/0/level", json!(-1), "**Example Skill"),
        ("/combat/hp", json!("310"), "Health"),
        ("/combat/max_hp", json!(-1), "Health"),
        ("/combat/food/quantity", json!(u64::MAX), "Food"),
        ("/combat/ammo/id", Value::Null, "Ammo"),
        ("/combat/spell", Value::Null, "Rune"),
        ("/bank/used", json!(1.5), "Bank"),
        ("/bank/max", Value::Null, "Bank"),
        ("/farming", Value::Null, "Farming"),
    ] {
        let mut data = data();
        *data.pointer_mut(pointer).unwrap() = value;
        let text = show(data);
        assert_eq!(line(&text, gone), None, "{pointer}");
        assert_eq!(text.lines().count(), FULL.lines().count() - 1, "{pointer}");
    }

    // Only the part of a skill's line that cannot be told is left out.
    let mut huge = data();
    huge["action"]["skills"][0]["xp_into_level"] = json!(u64::MAX);
    let mut nothing = data();
    nothing["action"]["skills"][0]["xp_into_level"] = json!(0);
    nothing["action"]["skills"][0]["xp_to_next_level"] = json!(0);
    for data in [huge, nothing] {
        let skill = line(&show(data), "**Example Skill").unwrap();
        assert!(!skill.contains('%'));
        assert!(skill.contains("XP an hour, next level <t:"));
    }
}

#[test]
fn the_rune_that_runs_out_first() {
    let mut data = data();
    data["combat"]["spell"]["runes"][0]["runs_out_at"] = Value::Null;
    assert!(
        line(&show(data), "Rune")
            .unwrap()
            .starts_with("Rune: ExampleMindRune, 1,500")
    );

    // It is the time that counts, not the place in the list.
    let mut data = self::data();
    data["combat"]["spell"]["runes"]
        .as_array_mut()
        .unwrap()
        .reverse();
    assert_eq!(
        line(&show(data), "Rune").unwrap(),
        "Rune: ExampleAirRune, 2,000 left, runs out <t:1798480201:R>"
    );
}

#[test]
fn times_with_offsets() {
    for (time, seconds) in [
        ("2026-12-29T06:30:01+13:00", Some(1_798_479_001_u64)),
        ("2026-12-29T06:30:01.1234567+13:00", Some(1_798_479_001)),
        ("2026-12-28T14:00:01-03:30", Some(1_798_479_001)),
        ("2026-12-28T17:30:01Z", Some(1_798_479_001)),
        ("2026-12-28T17:30:01.9999999Z", Some(1_798_479_001)),
        ("nonsense", None),
        ("", None),
        ("Z", None),
        ("+13:00", None),
        ("2026-12-29T06:30:01", None),
        ("2026-12-29T06:30:01+24:00", None),
        ("2026-12-29T06:30:01+13:60", None),
        ("2026-12-29T06:30:01+1300", None),
        ("2026-12-29 06:30:01Z", None),
        ("2026-13-29T06:30:01Z", None),
        ("1970-01-01T00:00:00Z", None),
        ("1970-01-01T01:00:00+13:00", None),
        ("2026-12-29T06:30:0é+13:00", None),
        ("2026-12-29T06:30é13:00", None),
        ("é", None),
        ("ééé", None),
    ] {
        let mut data = data();
        data["farming"]["next_ready_at"] = json!(time);
        let farming = line(&show(data), "Farming").unwrap();
        let mut expected = "Farming: 2 ready, 4 growing, 0 empty".to_owned();
        if let Some(seconds) = seconds {
            expected = format!("{expected}, next ready <t:{seconds}:R>");
        }
        assert_eq!(farming, expected, "{time}");
    }
}

#[test]
fn the_longest_answer_fits() {
    let most = 999_999_999_999_999_u64;
    let late = "9999-12-31T23:59:59.9999999-23:59";
    // Two UTF-16 units each, as an escaped character is.
    for name in ["\u{1f600}".repeat(300), "*".repeat(300)] {
        let supply = json!({ "id": name, "quantity": most, "runs_out_at": late });
        let skill = json!({
            "name": name, "level": most, "xp_into_level": most, "xp_to_next_level": 0,
            "xp_per_hour": most, "next_level_at": late,
        });
        let data = json!({
            "character": name,
            "action": { "target": name, "skills": vec![skill; 12] },
            "combat": {
                "hp": most, "max_hp": most, "food": supply, "ammo": supply,
                "spell": { "runes": [supply] },
            },
            "farming": { "ready": most, "growing": most, "empty": most, "next_ready_at": late },
            "ranching": { "needs_attention": true },
            "bank": { "used": most, "max": most },
        });
        let text = text(Some(&newest(data)), false, Duration::MAX);
        assert!(text.encode_utf16().count() <= MAX_DESCRIPTION);
        assert_eq!(text.lines().count(), 22);
        assert!(text.starts_with("No news"));
        assert!(text.contains("and 2 more skills"));
        assert!(text.lines().last().unwrap().starts_with("Updated "));
    }
}

#[test]
fn whole_lines_are_left_out_past_the_limit() {
    let lines = vec!["a".repeat(2000), "\u{1f600}".repeat(1047), "b".to_owned()];
    // 2,000, a line break and 2,094: one under the limit is left, and "b" needs two.
    let fitted = fit(&lines);
    assert_eq!(fitted.encode_utf16().count(), 4095);
    assert!(!fitted.ends_with('b'));
    assert_eq!(fit(&["a".repeat(4097), "b".to_owned()]), "");
    assert_eq!(fit(&["a".repeat(4096)]).len(), 4096);
}
