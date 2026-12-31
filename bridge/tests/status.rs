//! The embed of `/status`, from made-up snapshots and made-up time.

mod common;

use common::{ALICE_TOKEN, MOD_TOKEN, check_embed, example};
use melvor_bridge::Token;
use melvor_bridge::players::{Newest, Players, Roster};
use melvor_bridge::settings::PlayerToken;
use melvor_bridge::status::{MAX_DESCRIPTION, embed, fit, last_active, wall_clock};
use serde_json::{Value, json};
use std::time::Duration;

const ARRIVED: Duration = Duration::from_secs(1000);
/// The bridge's start, so that `ARRIVED` is 2026-12-28T17:30:01Z.
const STARTED: Duration = Duration::from_secs(1_798_478_001);
const AT: &str = "2026-12-28T17:30:01.000Z";
const GREY: u64 = 0x80848E;
const ORANGE: u64 = 0xF0A020;
const GREEN: u64 = 0x3BA55D;

fn data() -> Value {
    example("snapshot.json")["data"].clone()
}

fn newest(data: Value) -> Newest {
    let fresh_at = (!data.is_null()).then_some(ARRIVED);
    let last = (!data.is_null()).then(|| last_active(&data, ARRIVED));
    Newest {
        data,
        arrived: ARRIVED,
        fresh_at,
        last,
    }
}

fn checked(newest: Option<&Newest>, connected: bool, started: Duration, now: Duration) -> Value {
    let embed = serde_json::to_value(embed(newest, connected, started, now)).unwrap();
    check_embed(&embed);
    embed
}

/// `age` seconds after the snapshot came.
fn at(data: Value, connected: bool, age: u64) -> Value {
    let now = ARRIVED + Duration::from_secs(age);
    checked(Some(&newest(data)), connected, STARTED, now)
}

/// Connected, 3 seconds after the snapshot came.
fn answer(data: Value) -> Value {
    at(data, true, 3)
}

fn text<'a>(embed: &'a Value, key: &str) -> &'a str {
    embed[key].as_str().unwrap_or_default()
}

/// The description of [`answer`].
fn show(data: Value) -> String {
    text(&answer(data), "description").to_owned()
}

fn title(data: Value) -> String {
    text(&answer(data), "title").to_owned()
}

/// The line that starts with `start`, if there is one.
fn line(text: &str, start: &str) -> Option<String> {
    text.lines()
        .find(|line| line.starts_with(start))
        .map(str::to_owned)
}

const FULL: &str = "\
\u{2764}\u{fe0f} Health: 310 of 420
\u{2620}\u{fe0f} 240 kills an hour
\u{1fa99} 14,250 gold an hour

**Example Skill 62** \u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b1}\u{25b1}\u{25b1}\u{25b1} 67%
Level 63 <t:1798479601:R>. 36,000 XP an hour
**Example Mastered Skill 99**
12,000 XP an hour

**Runs out first**
\u{26a0}\u{fe0f} Example Air Rune: 2,000 left, <t:1798480201:R>
\u{26a0}\u{fe0f} Example Food: 18 left, <t:1798480801:R>
\u{1f3f9} Example Arrows: 640 left, <t:1798481401:R>
\u{1f52e} Example Mind Rune: 1,500 left, <t:1798482601:R>
\u{1f4e6} Example Potion: 24 left, <t:1798482601:R>
\u{1f64f} Example Prayer Points: 9,000 left, <t:1798515001:R>

\u{1f331} Farm: **2 ready**, 4 growing, next ready <t:1798481400:R>
\u{1f392} Bank: 180 of 200";

#[test]
fn the_example_in_full() {
    assert_eq!(
        answer(data()),
        json!({
            "author": { "name": "ExampleCharacter" },
            "title": "\u{2694}\u{fe0f} Fighting: Example Enemy",
            "description": FULL,
            "color": ORANGE,
            "footer": { "text": "Last updated" },
            "timestamp": AT,
        })
    );
}

#[test]
fn idle_ranching_and_no_news() {
    let mut data = data();
    data["action"] = Value::Null;
    data["combat"] = Value::Null;
    data["ranching"]["needs_attention"] = json!(true);
    let embed = at(data, false, 45);
    assert_eq!(text(&embed, "title"), "\u{23f8}\u{fe0f} Nothing is running");
    assert_eq!(embed["color"], GREY);
    assert_eq!(
        text(&embed, "description"),
        "\
No news from the game for 45 seconds. This is the last it sent.

\u{1f331} Farm: **2 ready**, 4 growing, next ready <t:1798481400:R>
\u{1f404} Ranch: needs attention
\u{1f392} Bank: 180 of 200"
    );
}

#[test]
fn null_snapshots_and_none() {
    let mut null = newest(Value::Null);
    for (connected, title, color) in [
        (true, "\u{1f4a4} No character is open", GREEN),
        (false, "\u{1f4a4} The game is closed", GREY),
    ] {
        // Nothing kept: only the title and the colour.
        assert_eq!(
            checked(Some(&null), connected, STARTED, ARRIVED),
            json!({ "title": title, "color": color })
        );
        assert_eq!(
            checked(None, connected, STARTED, ARRIVED),
            json!({
                "description": "Nothing has come from the game since the bridge started.",
                "color": GREY,
            })
        );
    }
    null.last = Some(last_active(&json!({}), ARRIVED));
    let embed = checked(Some(&null), true, STARTED, ARRIVED);
    assert_eq!(text(&embed, "description"), "Last seen <t:1798479001:R>");
    assert_eq!(embed["timestamp"], AT);
    assert_eq!(embed.get("author"), None);
}

#[test]
fn a_snapshot_with_nothing_to_show() {
    for data in [json!({}), json!("nonsense"), json!(7), json!([1])] {
        assert_eq!(
            answer(data),
            json!({
                "description": "The game sent nothing that can be shown.",
                "color": GREEN,
                "footer": { "text": "Last updated" },
                "timestamp": AT,
            })
        );
    }
}

#[test]
fn fresh_for_30_seconds_and_closed_after_2_minutes() {
    let fresh = at(data(), true, 30);
    assert!(!text(&fresh, "description").contains("No news"));
    assert_eq!(fresh["color"], ORANGE);
    for (connected, age, words) in [
        (true, 31, "31 seconds"),
        (true, 59, "59 seconds"),
        (true, 3599, "59 minutes"),
        (true, 3600, "1 hour"),
        (true, 86399, "23 hours"),
        (true, 86400, "1 day"),
        (true, 864_000, "10 days"),
        (false, 0, "less than a second"),
        (false, 1, "1 second"),
        (false, 60, "1 minute"),
        (false, 120, "2 minutes"),
    ] {
        let old = at(data(), connected, age);
        let start = format!(
            "No news from the game for {words}. This is the last it sent.\n\n\u{2764}\u{fe0f}"
        );
        assert!(text(&old, "description").starts_with(&start), "{age}");
        assert_eq!(
            text(&old, "title"),
            "\u{2694}\u{fe0f} Fighting: Example Enemy"
        );
        assert_eq!(old["color"], GREY);
        // No supply is warned of by an old snapshot.
        assert!(!text(&old, "description").contains('\u{26a0}'), "{age}");
        assert!(text(&old, "description").contains("\n\u{1f356} Example Food: 18 left"));
    }
    let closed = json!({
        "author": { "name": "ExampleCharacter" },
        "title": "\u{1f4a4} The game is closed",
        "description": "Last seen <t:1798479001:R>\nLast activity: Fighting, Example Enemy",
        "color": GREY,
        "footer": { "text": "Last updated" },
        "timestamp": AT,
    });
    assert_eq!(at(data(), false, 121), closed);
    let mut part = newest(data());
    part.fresh_at = Some(ARRIVED);
    let now = ARRIVED + Duration::from_millis(120_001);
    assert_eq!(checked(Some(&part), false, STARTED, now), closed);
}

/// The age and the time are by `fresh_at`, not by when the last one of any kind arrived.
#[test]
fn the_age_is_of_the_last_fresh_one() {
    let mut newest = newest(data());
    newest.arrived = ARRIVED + Duration::from_secs(600);
    let embed = checked(Some(&newest), true, STARTED, newest.arrived);
    assert!(text(&embed, "description").starts_with("No news from the game for 10 minutes."));
    assert_eq!(embed["timestamp"], AT);
}

#[test]
fn a_time_past_the_year_9999_leaves_out_the_footer() {
    let year_10000 = Duration::from_secs(253_402_300_800);
    let second = Duration::from_secs(1);
    for (arrival, stamp) in [
        (year_10000 - second, Some("9999-12-31T23:59:59.000Z")),
        (year_10000, None),
    ] {
        let started = arrival - ARRIVED;
        for connected in [true, false] {
            for data in [data(), Value::Null] {
                let mut newest = newest(data);
                newest.last = Some(last_active(&self::data(), ARRIVED));
                let embed = checked(Some(&newest), connected, started, ARRIVED);
                assert_eq!(embed.get("timestamp"), stamp.map(|s| json!(s)).as_ref());
                assert_eq!(embed.get("footer").is_some(), stamp.is_some());
                assert_eq!(embed["author"]["name"], "ExampleCharacter");
                assert!(embed.get("title").is_some() && embed.get("description").is_some());
            }
        }
    }
    assert_eq!(wall_clock(year_10000, Duration::ZERO), None);
    assert_eq!(wall_clock(Duration::MAX, Duration::MAX), None);
    let embed = checked(Some(&newest(data())), true, Duration::MAX, Duration::MAX);
    assert_eq!(embed.get("timestamp"), None);
}

#[test]
fn the_emoji_is_by_the_skills_id() {
    for (skill, emoji) in [
        ("Hunting", "\u{1f3f9}"),
        ("Woodcutting", "\u{1fa93}"),
        ("Fishing", "\u{1f3a3}"),
        ("Firemaking", "\u{1f525}"),
        ("Cooking", "\u{1f373}"),
        ("Mining", "\u{26cf}\u{fe0f}"),
        ("Smithing", "\u{1f528}"),
        ("Thieving", "\u{1f9b9}"),
        ("Fletching", "\u{1fab6}"),
        ("Crafting", "\u{1f9f5}"),
        ("Runecrafting", "\u{1f52e}"),
        ("Herblore", "\u{1f9ea}"),
        ("Agility", "\u{1f3c3}"),
        ("Astrology", "\u{2728}"),
        ("Beastcrafting", "\u{1f43e}"),
        ("Unheard", "\u{1f3ae}"),
    ] {
        let data = json!({ "action": { "skill_id": format!("MelvorBase:{skill}") } });
        assert_eq!(title(data), format!("{emoji} {skill}"));
    }
    let other = json!({ "action": { "skill_id": "OtherMod:Hunting" } });
    assert_eq!(title(other), "\u{1f3ae} Hunting");
    assert_eq!(title(data()), "\u{2694}\u{fe0f} Fighting: Example Enemy");
}

#[test]
fn the_title_from_what_there_is() {
    let hunting = |action: Value| title(json!({ "action": action }));
    let skills = json!([{ "id": "MelvorBase:Hunting", "name": "The Hunt", "level": 2 }]);
    let id = "MelvorBase:Hunting";
    assert_eq!(
        hunting(json!({ "skill_id": id, "skills": skills, "target": "Wild Wolf" })),
        "\u{1f3f9} The Hunt: Wild Wolf"
    );
    assert_eq!(hunting(json!({ "skill_id": id })), "\u{1f3f9} Hunting");
    assert_eq!(
        hunting(json!({ "target": "Wild Wolf" })),
        "\u{1f3ae} Wild Wolf"
    );
    assert_eq!(hunting(json!({ "skills": skills })), "");
    assert_eq!(hunting(Value::Null), "\u{23f8}\u{fe0f} Nothing is running");
    assert_eq!(title(json!({})), "");
    assert_eq!(title(json!({ "action": 7 })), "");
}

#[test]
fn bars_and_the_cap() {
    let skill = |into: Value, left: Value| {
        let mut data = data();
        data["action"]["skills"][0]["xp_into_level"] = into;
        data["action"]["skills"][0]["xp_to_next_level"] = left;
        line(&show(data), "**Example Skill").unwrap()
    };
    for (percent, bar) in [
        (
            0,
            "\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}",
        ),
        (
            9,
            "\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}",
        ),
        (
            10,
            "\u{25b0}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}",
        ),
        (
            99,
            "\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b1}",
        ),
        (
            100,
            "\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}",
        ),
    ] {
        assert_eq!(
            skill(json!(percent), json!(100 - percent)),
            format!("**Example Skill 62** {bar} {percent}%")
        );
    }
    assert_eq!(skill(Value::Null, Value::Null), "**Example Skill 62**");

    // At the cap there is no next level, whatever the time says.
    let mut capped = data();
    capped["action"]["skills"][1]["next_level_at"] = json!("2026-12-29T06:40:01Z");
    let text = show(capped);
    assert!(text.contains("\n**Example Mastered Skill 99**\n12,000 XP an hour\n\n"));
}

/// The cap is both XP values null, not one of them.
#[test]
fn one_null_xp_value_is_not_the_cap() {
    for key in ["xp_into_level", "xp_to_next_level"] {
        let mut data = data();
        data["action"]["skills"][0][key] = Value::Null;
        assert!(
            show(data)
                .contains("\n**Example Skill 62**\nLevel 63 <t:1798479601:R>. 36,000 XP an hour\n"),
            "{key}"
        );
    }
}

#[test]
fn the_second_line_of_a_skill() {
    let lines = |rate: Value, next: Value, level: u64| {
        let mut data = json!({ "action": { "skills": [{ "name": "S" }] } });
        let skill = &mut data["action"]["skills"][0];
        skill["level"] = json!(level);
        skill["xp_per_hour"] = rate;
        skill["next_level_at"] = next;
        show(data)
    };
    let next = json!("2026-12-28T17:40:01Z");
    assert_eq!(lines(Value::Null, Value::Null, 5), "**S 5**");
    assert_eq!(lines(json!(7), Value::Null, 5), "**S 5**\n7 XP an hour");
    assert_eq!(
        lines(Value::Null, next.clone(), 5),
        "**S 5**\nLevel 6 <t:1798479601:R>"
    );
    assert_eq!(
        lines(json!(7), next.clone(), 5),
        "**S 5**\nLevel 6 <t:1798479601:R>. 7 XP an hour"
    );
    // The next level would pass the limit of a number.
    assert_eq!(
        lines(json!(7), next, 999_999_999_999_999),
        "**S 999,999,999,999,999**\n7 XP an hour"
    );
}

#[test]
fn one_skill_of_the_title_needs_no_name() {
    let skills = |skill_id: &str, entries: Value| {
        show(json!({ "action": { "skill_id": skill_id, "skills": entries } }))
    };
    let own = json!({ "id": "MelvorBase:Hunting", "level": 81 });
    let named = json!({ "id": "MelvorBase:Hunting", "name": "Hunting", "level": 81 });
    assert_eq!(skills("MelvorBase:Hunting", json!([own])), "**Level 81**");
    assert_eq!(
        skills("MelvorBase:Combat", json!([named])),
        "**Hunting 81**"
    );
    assert_eq!(
        skills("MelvorBase:Hunting", json!([named, named])),
        "**Hunting 81**\n**Hunting 81**"
    );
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
    assert_eq!(shown[0], "**Skill1 1**");
    assert_eq!(shown[9], "**Skill10 10**");
    assert!(twelve.contains("\nand 2 more skills\n"));
    assert!(skills(11).contains("\nand 1 more skill\n"));
    assert!(!skills(10).contains("more skill"));
}

/// The lines of the two rates, outside a fight and in one, with no skill and no health.
fn rates(actions: Value, gold: Value, fight: bool) -> String {
    let mut data = json!({ "action": {} });
    data["action"]["actions_per_hour"] = actions;
    data["action"]["gold_per_hour"] = gold;
    if fight {
        data["combat"] = json!({});
    }
    let shown = answer(data);
    let text = text(&shown, "description");
    match text {
        "The game sent nothing that can be shown." => String::new(),
        text => text.to_owned(),
    }
}

#[test]
fn actions_or_kills_and_gold_an_hour() {
    let actions = |count: &str| format!("\u{1f501} {count} an hour");
    let kills = |count: &str| format!("\u{2620}\u{fe0f} {count} an hour");
    let gold = |amount: &str| format!("\u{1fa99} {amount} gold an hour");
    for (fight, many, one) in [
        (false, actions("312 actions"), actions("1 action")),
        (true, kills("312 kills"), kills("1 kill")),
    ] {
        let both = rates(json!(312), json!(14250), fight);
        assert_eq!(both, format!("{many}\n{}", gold("14,250")));
        assert_eq!(rates(json!(312), Value::Null, fight), many);
        assert_eq!(rates(json!(1), Value::Null, fight), one);
        for (value, amount) in [
            (json!(14250), "14,250"),
            (json!(1), "1"),
            (json!(-1200), "-1,200"),
            (json!(999_999_999_999_999_i64), "999,999,999,999,999"),
            (json!(-999_999_999_999_999_i64), "-999,999,999,999,999"),
        ] {
            assert_eq!(rates(Value::Null, value, fight), gold(amount));
        }
        for nothing in [
            Value::Null,
            json!(0),
            json!(1.5),
            json!(312.0),
            json!("312"),
            json!(i64::MIN),
            json!(u64::MAX),
            json!(1_000_000_000_000_000_i64),
            json!(-1_000_000_000_000_000_i64),
        ] {
            assert_eq!(
                rates(nothing.clone(), nothing.clone(), fight),
                "",
                "{nothing}"
            );
        }
        assert_eq!(rates(json!(-1), Value::Null, fight), "");
        assert_eq!(rates(json!(i64::MAX), json!(i64::MAX), fight), "");
    }
}

#[test]
fn the_rates_stand_below_the_skills_or_the_health() {
    let mut data = data();
    data["action"]["actions_per_hour"] = json!(48);
    data["action"]["gold_per_hour"] = json!(-1200);
    let fight = FULL
        .replace("240 kills", "48 kills")
        .replace("14,250 gold", "-1,200 gold");
    assert_eq!(show(data.clone()), fight);

    data["combat"] = Value::Null;
    let text = show(data);
    assert!(text.contains(
        "\n12,000 XP an hour\n\u{1f501} 48 actions an hour\n\u{1fa99} -1,200 gold an hour\n\n"
    ));
    // An older mod sends neither.
    let mut old = self::data();
    let action = old["action"].as_object_mut().unwrap();
    action.remove("actions_per_hour");
    action.remove("gold_per_hour");
    let text = show(old);
    assert!(!text.contains("\u{1fa99}") && !text.contains("\u{2620}"));
}

#[test]
fn health_is_rounded_down() {
    let mut data = data();
    data["combat"]["hp"] = json!(309.9);
    data["combat"]["max_hp"] = json!(1420.5);
    assert_eq!(
        line(&show(data), "\u{2764}\u{fe0f}").unwrap(),
        "\u{2764}\u{fe0f} Health: 309 of 1,420"
    );
}

/// A made-up supply that runs out `seconds` after the snapshot came.
fn supply(id: &str, seconds: Option<u64>) -> Value {
    let at =
        seconds.map(|seconds| wall_clock(STARTED + ARRIVED, Duration::from_secs(seconds)).unwrap());
    json!({ "id": id, "quantity": 100, "runs_out_at": at })
}

/// The supplies' lines, outside a fight and in one, without the heading.
fn supply_lines(list: &[Value], fight: bool) -> Vec<String> {
    let mut data = json!({ "action": { "supplies": list } });
    if fight {
        data["combat"] = json!({});
    }
    let text = show(data);
    let mut lines: Vec<String> = text.lines().map(str::to_owned).collect();
    if fight {
        assert_eq!(lines.remove(0), "**Runs out first**");
    }
    lines
}

/// The names in the lines.
fn names(lines: &[String]) -> Vec<&str> {
    lines
        .iter()
        .filter_map(|line| line.split_once(' ')?.1.split_once(':'))
        .map(|(name, _)| name)
        .collect()
}

#[test]
fn supplies_soonest_first_and_at_most_6() {
    let list = [
        supply("none1", None),
        supply("late", Some(9000)),
        supply("tie1", Some(5000)),
        supply("tie2", Some(5000)),
        supply("soon", Some(4000)),
        supply("none2", None),
        supply("last", Some(9999)),
    ];
    for fight in [false, true] {
        let lines = supply_lines(&list, fight);
        assert_eq!(
            names(&lines),
            ["soon", "tie1", "tie2", "late", "last", "none1"]
        );
        assert_eq!(lines.last().unwrap(), "and 1 more");
        assert_eq!(lines[5], "\u{1f4e6} none1: 100 left");
    }
}

#[test]
fn a_long_list_of_supplies_is_put_in_order() {
    for count in [21_u64, 48, 64, 3000] {
        // Made-up, mixed up times with many ties, and about a third without one.
        let time = |n: u64| (n % 3 != 1).then(|| 4000 + (n * 7919 % 13) * 60);
        let list: Vec<Value> = (0..count)
            .map(|n| supply(&format!("s{n}"), time(n)))
            .collect();
        let mut expected: Vec<u64> = (0..count).collect();
        expected.sort_by_key(|n| (time(*n).is_none(), time(*n), *n));
        let expected: Vec<String> = expected.iter().take(6).map(|n| format!("s{n}")).collect();
        for fight in [false, true] {
            let lines = supply_lines(&list, fight);
            assert_eq!(names(&lines), expected, "{count}");
            assert_eq!(lines.last().unwrap(), &format!("and {} more", count - 6));
        }
    }
    let same = vec![supply("one", Some(4000)); 3000];
    for fight in [false, true] {
        assert_eq!(supply_lines(&same, fight).len(), 1);
    }
}

#[test]
fn an_id_is_shown_once_and_the_soonest_stays() {
    let mut data = data();
    data["action"]["supplies"] = json!([
        { "id": "MelvorBase:ExampleFood", "quantity": 7, "runs_out_at": "2026-12-29T06:35:01+13:00" },
    ]);
    let text = show(data);
    assert_eq!(text.matches("ExampleFood").count(), 1);
    assert!(text.contains("\u{26a0}\u{fe0f} ExampleFood: 7 left, <t:1798479301:R>"));
    assert!(!text.contains("Example Food"));
}

#[test]
fn the_emoji_of_a_supply() {
    let lines = |skill: &str, fight: bool, kind: &str| {
        let mut data = json!({ "action": {
            "skill_id": skill,
            "supplies": [{ "id": "a:Thing", "kind": kind, "quantity": 1 }],
        }});
        if fight {
            data["combat"] = json!({});
        }
        show(data)
    };
    let hunting = "MelvorBase:Hunting";
    let other = "MelvorBase:Fishing";
    for kind in ["item", "currency"] {
        assert_eq!(lines(hunting, false, kind), "\u{1faa4} Thing: 1 left");
    }
    assert!(lines(other, true, "currency").ends_with("\n\u{1f64f} Thing: 1 left"));
    assert_eq!(lines(other, false, "currency"), "\u{1fa99} Thing: 1 left");
    assert_eq!(lines(other, false, "item"), "\u{1f4e6} Thing: 1 left");
    assert!(lines(other, true, "item").ends_with("\n\u{1f4e6} Thing: 1 left"));
}

#[test]
fn a_warning_within_30_minutes_or_with_none_left() {
    let one = |supply: Value| answer(json!({ "action": { "supplies": [supply] } }));
    // 3 seconds have passed.
    for (seconds, warned) in [(1803, true), (1804, false), (0, true)] {
        let embed = one(supply("a", Some(seconds)));
        assert_eq!(
            text(&embed, "description").starts_with("\u{26a0}\u{fe0f} a:"),
            warned
        );
        assert_eq!(embed["color"], if warned { ORANGE } else { GREEN });
    }
    let none = one(json!({ "id": "a", "quantity": 0 }));
    assert_eq!(text(&none, "description"), "\u{26a0}\u{fe0f} a: 0 left");
    assert_eq!(none["color"], ORANGE);
}

#[test]
fn farm_ranch_and_bank_with_parts_missing() {
    let farm = |farming: Value| show(json!({ "farming": farming, "character": "c" }));
    for (farming, expected) in [
        (
            json!({ "ready": 4, "growing": 13 }),
            "\u{1f331} Farm: **4 ready**, 13 growing",
        ),
        (
            json!({ "ready": 0, "growing": 0, "empty": 9 }),
            "\u{1f331} Farm: 9 empty",
        ),
        (
            json!({ "next_ready_at": "2026-12-28T17:30:01Z" }),
            "\u{1f331} Farm: next ready <t:1798479001:R>",
        ),
        (json!({ "ready": 0, "growing": 0, "empty": 0 }), ""),
        (json!({}), ""),
    ] {
        assert_eq!(farm(farming), expected);
    }
    for ranching in [json!({ "needs_attention": false }), json!({})] {
        assert_eq!(show(json!({ "ranching": ranching, "character": "c" })), "");
    }
    for bank in [json!({ "used": 1 }), json!({ "max": 1 })] {
        assert_eq!(show(json!({ "bank": bank, "character": "c" })), "");
    }
    for (used, emoji, color) in [
        (194, "\u{1f392}", GREEN),
        (195, "\u{26a0}\u{fe0f}", ORANGE),
        (201, "\u{26a0}\u{fe0f}", ORANGE),
    ] {
        let data = json!({ "bank": { "used": used, "max": 200 } });
        let embed = answer(data.clone());
        assert_eq!(
            text(&embed, "description"),
            format!("{emoji} Bank: {used} of 200")
        );
        assert_eq!(embed["color"], color);
        // Without news the bank still warns, and the colour is grey.
        let old = at(data, true, 31);
        assert!(text(&old, "description").ends_with(&format!("{emoji} Bank: {used} of 200")));
        assert_eq!(old["color"], GREY);
    }
}

#[test]
fn empty_lines_only_between_the_parts() {
    for combination in 0..256_u32 {
        let has = |part: u32| combination & (1 << part) != 0;
        for fight in [false, true] {
            let mut data = json!({ "character": "c", "action": {} });
            if fight {
                data["combat"] = json!({});
                if has(1) {
                    data["combat"] = json!({ "hp": 1, "max_hp": 2 });
                }
            }
            if has(2) {
                data["action"]["skills"] = json!([{ "name": "S", "level": 1 }]);
            }
            if has(7) {
                data["action"]["actions_per_hour"] = json!(2);
                data["action"]["gold_per_hour"] = json!(3);
            }
            if has(3) {
                data["action"]["supplies"] = json!([{ "id": "a", "quantity": 1 }]);
            }
            if has(4) {
                data["farming"] = json!({ "growing": 1 });
            }
            if has(5) {
                data["ranching"] = json!({ "needs_attention": true });
            }
            if has(6) {
                data["bank"] = json!({ "used": 1, "max": 100 });
            }

            let mut parts: Vec<Vec<&str>> = Vec::new();
            if has(0) {
                parts.push(vec![
                    "No news from the game for 31 seconds. This is the last it sent.",
                ]);
            }
            let mut health = Vec::new();
            let mut skills = Vec::new();
            if fight && has(1) {
                health.push("\u{2764}\u{fe0f} Health: 1 of 2");
            }
            if has(2) {
                skills.push("**S 1**");
            }
            if has(7) && fight {
                health.extend([
                    "\u{2620}\u{fe0f} 2 kills an hour",
                    "\u{1fa99} 3 gold an hour",
                ]);
            } else if has(7) {
                skills.extend(["\u{1f501} 2 actions an hour", "\u{1fa99} 3 gold an hour"]);
            }
            parts.extend([health, skills]);
            let mut rest = Vec::new();
            if has(3) && fight {
                parts.push(vec!["**Runs out first**", "\u{1f4e6} a: 1 left"]);
            } else if has(3) {
                rest.push("\u{1f4e6} a: 1 left");
            }
            for (part, line) in [
                (4, "\u{1f331} Farm: 1 growing"),
                (5, "\u{1f404} Ranch: needs attention"),
                (6, "\u{1f392} Bank: 1 of 100"),
            ] {
                if has(part) {
                    rest.push(line);
                }
            }
            parts.push(rest);
            parts.retain(|part| !part.is_empty());
            let expected: Vec<String> = parts.iter().map(|part| part.join("\n")).collect();

            let age = if has(0) { 31 } else { 3 };
            let embed = at(data, true, age);
            let shown = text(&embed, "description");
            if expected.is_empty() {
                // The character alone: no description.
                assert_eq!(embed.get("description"), None);
            } else {
                assert_eq!(shown, expected.join("\n\n"), "{combination} {fight}");
            }
        }
    }
}

/// Formatting, a link, a mention, line breaks and characters that turn the direction of text.
const HOSTILE: &str = " *a*\r\n[b](http://c.example)@everyone\u{202e}\u{2066} ";
const CUT: &str = "*a*[b](http://c.example)@everyone";
const SAFE: &str = "\\*a\\*\\[b\\]\\(http\\:\\/\\/c\\.example\\)\\@everyone";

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
        data["action"]["skill_id"] = json!("MelvorBase:ExampleSkill");
        data["action"]["target"] = json!(name);
        data["action"]["skills"][0]["name"] = json!(name);
        data["combat"]["food"]["name"] = json!(name);
        // Without a name, the id's part is shown.
        let ammo = data["combat"]["ammo"].as_object_mut().unwrap();
        ammo.remove("name");
        ammo.insert("id".to_owned(), json!(format!("MelvorBase:{name}")));
        let embed = answer(data);
        assert_eq!(text(&embed, "title"), format!("\u{1f3ae} {safe}: {safe}"));
        let description = text(&embed, "description");
        assert!(description.contains(&format!("\n**{safe} 62**")));
        assert!(description.contains(&format!("\n\u{26a0}\u{fe0f} {safe}: 18 left")));
        assert!(description.contains(&format!("\n\u{1f3f9} {safe}: 640 left")));
    }
    let mut nothing = data();
    nothing["character"] = json!("\n \u{7}");
    assert_eq!(answer(nothing).get("author"), None);
}

#[test]
fn a_hostile_character_is_escaped_everywhere_but_the_author() {
    let mut data = data();
    data["character"] = json!(HOSTILE);
    data["action"]["target"] = json!(HOSTILE);
    let null = |connected| {
        let mut newest = newest(Value::Null);
        newest.last = Some(last_active(&data, ARRIVED));
        checked(Some(&newest), connected, STARTED, ARRIVED)
    };
    let seen = "Last seen <t:1798479001:R>";
    let activity = format!("{seen}\nLast activity: Fighting, {SAFE}");
    for (embed, description) in [
        (answer(data.clone()), None),
        (at(data.clone(), true, 31), None),
        (at(data.clone(), false, 121), Some(&activity)),
        (null(true), Some(&activity)),
        (null(false), Some(&activity)),
    ] {
        assert_eq!(embed["author"], json!({ "name": CUT }));
        for key in ["title", "description"] {
            assert!(!text(&embed, key).contains(CUT), "{embed}");
        }
        match description {
            Some(description) => assert_eq!(text(&embed, "description"), description),
            None => assert_eq!(
                text(&embed, "title"),
                format!("\u{2694}\u{fe0f} Fighting: {SAFE}")
            ),
        }
    }
}

#[test]
fn hostile_ids_are_escaped() {
    for (id, safe) in [
        (format!("MelvorBase:{HOSTILE}"), SAFE),
        (
            "*a*\n[b](c.example)@x".to_owned(),
            "\\*a\\*\\[b\\]\\(c\\.example\\)\\@x",
        ),
    ] {
        let data = json!({ "action": {
            "skill_id": id,
            "supplies": [{ "id": id, "quantity": 100, "kind": HOSTILE }],
        }});
        let embed = answer(data.clone());
        assert_eq!(text(&embed, "title"), format!("\u{1f3ae} {safe}"));
        assert_eq!(
            text(&embed, "description"),
            format!("\u{1f4e6} {safe}: 100 left")
        );
        let closed = at(data, false, 121);
        assert_eq!(
            text(&closed, "description"),
            format!("Last seen <t:1798479001:R>\nLast activity: {safe}")
        );
    }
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

/// The owner's and another player's embeds after `datas`, as far as the bridge takes them: connected, then
/// closed.
fn through_players(datas: &[Value]) -> Vec<(Value, Value)> {
    let alice = PlayerToken {
        name: "alice".to_owned(),
        token: Token::new(ALICE_TOKEN),
    };
    let roster = Roster::new(Token::new(MOD_TOKEN), vec![alice]);
    let mut players = Players::new(&roster, Duration::from_secs(300), STARTED);
    let both = roster.ids().map(|player| {
        let connection = players.hello(player, ARRIVED);
        for data in datas {
            players.on_snapshot(connection, ARRIVED, data.clone());
        }
        let newest = players.snapshot(player);
        let now = ARRIVED + Duration::from_secs(3);
        let shown = checked(newest.as_ref(), true, STARTED, now);
        let late = ARRIVED + Duration::from_secs(121);
        (shown, checked(newest.as_ref(), false, STARTED, late))
    });
    both.collect()
}

#[test]
fn every_value_missing_or_absurd() {
    let mut hunting = data();
    hunting["action"]["skill_id"] = json!("MelvorBase:Hunting");
    hunting["action"]["skills"][0]["id"] = json!("MelvorBase:Hunting");
    hunting["combat"] = Value::Null;
    let rated = |mut data: Value| {
        data["action"]["actions_per_hour"] = json!(312);
        data["action"]["gold_per_hour"] = json!(14250);
        data
    };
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
        json!(999_999_999_999_999_u64),
        json!(1_000_000_000_000_000_u64),
    ];
    let check = |data: Value, what: &str| {
        // Gold can be below 0.
        let gold_below_0 = data.pointer("/action/gold_per_hour") == Some(&json!(-1));
        // A null after it: what is kept of it.
        let after = through_players(&[data.clone(), Value::Null]);
        let shown = through_players(&[data]);
        for (connected, closed) in shown.iter().chain(&after) {
            for embed in [connected, closed] {
                // Refused by the bridge: nothing was kept.
                if embed.get("title").is_none() && embed.get("timestamp").is_none() {
                    continue;
                }
                if let Some(timestamp) = embed.get("timestamp") {
                    assert_eq!(timestamp, AT, "{what}");
                }
                let mut rest = embed.clone();
                rest.as_object_mut().unwrap().remove("timestamp");
                rest.as_object_mut().unwrap().remove("color");
                // Numbers are shown with separators, which would hide one from the search.
                let mut plain = rest.to_string().replace(',', "");
                if gold_below_0 {
                    plain = plain.replace("-1 gold an hour", "");
                }
                for shown in ["18446744", "9223372", "1000000000000000", "-1"] {
                    assert!(!plain.contains(shown), "{what}: {embed}");
                }
            }
        }
    };
    for base in [rated(data()), rated(hunting)] {
        let mut all = Vec::new();
        pointers(&base, "", &mut all);
        for pointer in &all {
            let (parent, key) = pointer.rsplit_once('/').unwrap();
            let mut missing = base.clone();
            if let Some(Value::Object(map)) = missing.pointer_mut(parent) {
                map.remove(key);
                check(missing, pointer);
            }
            for value in &absurd {
                // The one value that is in range.
                if value == &json!(999_999_999_999_999_u64) && !pointer.ends_with("/level") {
                    continue;
                }
                let mut data = base.clone();
                *data.pointer_mut(pointer).unwrap() = value.clone();
                check(data, &format!("{pointer} {value}"));
            }
        }
    }
}

#[test]
fn an_absurd_health_leaves_out_the_line() {
    for key in ["hp", "max_hp"] {
        for value in [json!(1.0e308), json!(1_000_000_000_000_000_u64)] {
            let mut data = data();
            data["combat"][key] = value.clone();
            assert_eq!(line(&show(data), "\u{2764}\u{fe0f}"), None, "{key} {value}");
        }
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
        let farming = line(&show(data), "\u{1f331} Farm").unwrap();
        assert_eq!(farming.contains("<t:1798479001:R>"), read, "{time}");
    }
}

#[test]
fn a_line_without_its_values_is_left_out() {
    for (pointer, value, gone) in [
        ("/action/skills/0/name", json!(1), "**Example Skill"),
        ("/action/skills/0/level", json!(-1), "**Example Skill"),
        ("/combat/hp", json!("310"), "\u{2764}\u{fe0f}"),
        ("/combat/max_hp", json!(-1), "\u{2764}\u{fe0f}"),
        (
            "/combat/food/quantity",
            json!(u64::MAX),
            "\u{26a0}\u{fe0f} Example Food",
        ),
        ("/combat/ammo/id", Value::Null, "\u{1f3f9}"),
        ("/combat/spell", Value::Null, "\u{1f52e}"),
        ("/bank/used", json!(1.5), "\u{1f392}"),
        ("/bank/max", Value::Null, "\u{1f392}"),
        ("/farming", Value::Null, "\u{1f331}"),
    ] {
        let mut data = data();
        *data.pointer_mut(pointer).unwrap() = value;
        assert_eq!(line(&show(data), gone), None, "{pointer}");
    }

    // Only the part of a skill's line that cannot be told is left out.
    let mut huge = data();
    huge["action"]["skills"][0]["xp_into_level"] = json!(u64::MAX);
    let mut nothing = data();
    nothing["action"]["skills"][0]["xp_into_level"] = json!(0);
    nothing["action"]["skills"][0]["xp_to_next_level"] = json!(0);
    for data in [huge, nothing] {
        let text = show(data);
        assert!(!text.contains('%'));
        assert!(text.contains("Level 63 <t:1798479601:R>. 36,000 XP an hour"));
    }
}

#[test]
fn what_is_kept_is_short() {
    let long = "*".repeat(60_000);
    let data = json!({
        "character": long,
        "action": {
            "skill_id": "a:b", "target": long,
            "skills": [{ "id": "a:b", "name": long, "level": 999_999_999_999_999_u64 }],
        },
    });
    let last = last_active(&data, ARRIVED);
    assert_eq!(last.character.unwrap(), "*".repeat(50));
    assert!(last.activity.unwrap().len() <= 250);
}

#[test]
fn the_longest_answer_fits() {
    let most = 999_999_999_999_999_u64;
    let late = "9999-12-31T23:59:59.9999999-23:59";
    // Two UTF-16 units each, as an escaped character is.
    for name in ["\u{1f600}".repeat(300), "*".repeat(300)] {
        let supply =
            |id: &str| json!({ "id": id, "name": name, "quantity": most, "runs_out_at": late });
        let skill = json!({
            "name": name, "level": most - 1, "xp_into_level": most, "xp_to_next_level": 0,
            "xp_per_hour": most, "next_level_at": late,
        });
        let runes: Vec<Value> = ["c", "d", "e", "f", "g", "h"].map(supply).into();
        let data = json!({
            "character": name,
            "action": {
                "skill_id": name, "target": name, "skills": vec![skill; 12],
                "actions_per_hour": most, "gold_per_hour": -999_999_999_999_999_i64,
                "supplies": [supply("i")],
            },
            "combat": {
                "hp": most, "max_hp": most, "food": supply("a"), "ammo": supply("b"),
                "spell": { "runes": runes },
            },
            "farming": { "ready": most, "growing": most, "empty": most, "next_ready_at": late },
            "ranching": { "needs_attention": true },
            "bank": { "used": most, "max": most },
        });
        // `check_embed` counts the limits.
        let embed = checked(Some(&newest(data)), true, STARTED, Duration::MAX);
        let text = text(&embed, "description");
        assert!(text.encode_utf16().count() <= MAX_DESCRIPTION);
        assert!(text.starts_with("No news"));
        let count = |start: &str| text.lines().filter(|l| l.starts_with(start)).count();
        assert_eq!(count("**"), 11);
        assert_eq!(count("Level 999,999,999,999,999 <t:"), 10);
        assert_eq!(count("\u{1f501} 999,999,999,999,999 actions"), 0);
        assert_eq!(count("\u{2620}\u{fe0f} 999,999,999,999,999 kills"), 1);
        assert_eq!(count("\u{1fa99} -999,999,999,999,999 gold"), 1);
        assert!(text.contains("\nand 2 more skills\n\n**Runs out first**\n"));
        assert_eq!(
            count("\u{1f356}") + count("\u{1f3f9}") + count("\u{1f52e}"),
            6
        );
        assert!(text.contains("\nand 3 more\n\n\u{1f331}"));
        assert!(
            text.lines()
                .last()
                .unwrap()
                .starts_with("\u{26a0}\u{fe0f} Bank: ")
        );
        assert!(embed.get("author").is_some() && embed.get("title").is_some());
        assert!(embed.get("footer").is_some());
    }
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
        let farming = line(&show(data), "\u{1f331} Farm").unwrap();
        let mut expected = "\u{1f331} Farm: **2 ready**, 4 growing".to_owned();
        if let Some(seconds) = seconds {
            expected = format!("{expected}, next ready <t:{seconds}:R>");
        }
        assert_eq!(farming, expected, "{time}");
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

#[test]
fn the_last_activity_names_the_skill_and_its_level() {
    let data = json!({ "action": {
        "skill_id": "MelvorBase:Hunting",
        "target": "Wild Wolf",
        "skills": [
            { "id": "MelvorBase:Agility", "name": "Agility", "level": 7 },
            { "id": "MelvorBase:Hunting", "name": "The Hunt", "level": 81 },
        ],
    }});
    assert_eq!(
        text(&at(data, false, 121), "description"),
        "Last seen <t:1798479001:R>\nLast activity: The Hunt, Wild Wolf, level 81"
    );
}

#[test]
fn the_last_activity_of_an_idle_character() {
    let idle = json!({ "action": null });
    let expected = "Last seen <t:1798479001:R>\nLast activity: nothing running";
    assert_eq!(text(&at(idle.clone(), false, 121), "description"), expected);
    let mut open = newest(Value::Null);
    open.last = Some(last_active(&idle, ARRIVED));
    let embed = checked(Some(&open), true, STARTED, ARRIVED);
    assert_eq!(text(&embed, "description"), expected);
}

#[test]
fn an_unreadable_entry_leaves_out_only_itself() {
    let supply = |id: &str| json!({ "id": id, "quantity": 100 });
    // No id, no quantity and no object at all, between good ones.
    let list = |first: &str, second: &str, third: &str| {
        json!([
            supply(first),
            { "quantity": 100 },
            supply(second),
            { "id": "bad" },
            null,
            supply(third),
        ])
    };
    let used = json!({ "action": { "supplies": list("a", "b", "c") } });
    assert_eq!(
        show(used),
        "\u{1f4e6} a: 100 left\n\u{1f4e6} b: 100 left\n\u{1f4e6} c: 100 left"
    );
    let runes = json!({ "combat": { "spell": { "runes": list("d", "e", "f") } } });
    assert_eq!(
        show(runes),
        "**Runs out first**\n\u{1f52e} d: 100 left\n\u{1f52e} e: 100 left\n\u{1f52e} f: 100 left"
    );
    let skills = json!({ "action": { "skills": [
        { "name": "A", "level": 1 },
        { "name": "NoLevel" },
        { "name": "B", "level": 2 },
        { "level": 9 },
        null,
        { "name": "C", "level": 3 },
    ] } });
    assert_eq!(show(skills), "**A 1**\n**B 2**\n**C 3**");
}
