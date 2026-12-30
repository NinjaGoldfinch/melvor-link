//! What `/status` says of a player's newest snapshot, and what is kept of it for a closed game, as plain code
//! that takes the time as a value.
//!
//! The snapshot is whatever a mod with a token sent, so every value in it may be missing, of another type or
//! absurd. A panic stops the whole bridge, hence the lints below.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use crate::players::Newest;
use serde::Serialize;
use serde_json::Value;
use std::collections::HashSet;
use std::fmt::Write;
use std::time::{Duration, UNIX_EPOCH};

/// Discord's limit for an embed's description. It is counted here in UTF-16 units, which is never fewer
/// than the characters.
pub const MAX_DESCRIPTION: usize = 4096;
/// A snapshot older than this is told as old news.
const FRESH_FOR: Duration = Duration::from_secs(30);
/// Without a connection, a game that has been silent for longer counts as closed. The mod can pause 60
/// seconds between attempts.
const CLOSED_AFTER: Duration = Duration::from_secs(120);
/// A supply that runs out this soon gets a warning.
const WARN_WITHIN: Duration = Duration::from_secs(1800);
/// A bank with this many free slots, or fewer, gets a warning.
const BANK_LOW: u64 = 5;
const MAX_SKILLS: usize = 10;
const MAX_SUPPLIES: usize = 6;
const BAR_CELLS: usize = 10;
const MAX_NAME: usize = 50;
/// A larger number, or one below 0, counts as missing.
const MAX_NUMBER: u64 = 999_999_999_999_999;
const MAX_TIME: usize = 64;

const GREY: u32 = 0x80848E;
const ORANGE: u32 = 0xF0A020;
const GREEN: u32 = 0x3BA55D;

const COMBAT: &str = "MelvorBase:Combat";
const HUNTING: &str = "MelvorBase:Hunting";
const WARNING: &str = "\u{26a0}\u{fe0f}";
const FOOTER: &str = "Last updated";
const NOTHING_YET: &str = "Nothing has come from the game since the bridge started.";
/// For a snapshot of which no part can be shown.
const NOTHING_TO_SHOW: &str = "The game sent nothing that can be shown.";

/// The one embed of an answer. It has no field that could hold an address.
#[derive(Debug, Default, Serialize)]
pub struct Embed {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub author: Option<Author>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub color: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer: Option<Footer>,
    /// RFC 3339. Discord shows it in the reader's time zone.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub timestamp: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct Author {
    pub name: String,
}

#[derive(Debug, Serialize)]
pub struct Footer {
    pub text: &'static str,
}

/// What is kept of the last snapshot that was not null, to tell of a game that has closed. Its texts are cut
/// and cleaned before they are kept.
#[derive(Debug, Clone)]
pub struct LastActive {
    /// When the last fresh snapshot came, by the bridge's clock.
    pub seen_at: Duration,
    /// Without backslashes: only for an embed's author, where Discord shows no formatting.
    pub character: Option<String>,
    /// The skill, target and level, or that nothing was running. Cleaned and cut, but without backslashes:
    /// `/status` escapes it, and the hub does that for its own texts.
    pub activity: Option<String>,
}

pub fn last_active(data: &Value, seen_at: Duration) -> LastActive {
    let activity = data.get("action").and_then(|action| {
        if action.is_null() {
            return Some("nothing running".to_owned());
        }
        let skill_id = action.get("skill_id").and_then(Value::as_str);
        let level = entries(action)
            .iter()
            .find(|entry| skill_id.is_some() && entry.get("id").and_then(Value::as_str) == skill_id)
            .and_then(|entry| number(entry, "level"))
            .map(|level| format!("level {}", grouped(level)));
        let parts: Vec<String> = [
            plain_skill_name(action),
            action.get("target").and_then(Value::as_str).and_then(cut),
            level,
        ]
        .into_iter()
        .flatten()
        .collect();
        (!parts.is_empty()).then(|| parts.join(", "))
    });
    LastActive {
        seen_at,
        character: character(data),
        activity,
    }
}

/// The wall-clock time `now` after a start at `started`, in RFC 3339. None past the year 9999.
pub fn wall_clock(started: Duration, now: Duration) -> Option<String> {
    let time = UNIX_EPOCH.checked_add(started.saturating_add(now))?;
    let mut text = String::new();
    // `to_string` and `format!` would panic where this gives an error.
    write!(text, "{}", humantime::format_rfc3339_millis(time)).ok()?;
    Some(text)
}

/// `started` is the wall-clock time of the bridge's start, since 1970, and `now` the time since then.
pub fn embed(newest: Option<&Newest>, connected: bool, started: Duration, now: Duration) -> Embed {
    let Some(newest) = newest else {
        return Embed {
            description: Some(NOTHING_YET.to_owned()),
            color: Some(GREY),
            ..Embed::default()
        };
    };
    let data = &newest.data;
    let age = newest.fresh_at.map(|at| now.saturating_sub(at));
    let closed = !connected && (data.is_null() || age.is_some_and(|age| age > CLOSED_AFTER));
    if closed || data.is_null() {
        return away(newest.last.as_ref(), closed, started);
    }

    let news = age.filter(|age| !connected || *age > FRESH_FOR);
    // None when there is no news: an old supply gets no warning.
    let soon = news
        .is_none()
        .then(|| started.saturating_add(now).saturating_add(WARN_WITHIN));
    let mut warned = false;

    let action = data.get("action");
    let combat = data.get("combat").filter(|combat| combat.is_object());
    let mut supplied = supplies(action, combat, soon, &mut warned);
    let mut rest = Vec::new();
    if combat.is_none() {
        rest.append(&mut supplied);
    }
    rest.extend(data.get("farming").and_then(farm));
    let attention = data.get("ranching").and_then(|r| r.get("needs_attention"));
    if attention.and_then(Value::as_bool) == Some(true) {
        rest.push("\u{1f404} Ranch: needs attention".to_owned());
    }
    rest.extend(
        data.get("bank")
            .and_then(|bank| bank_line(bank, &mut warned)),
    );

    let mut health: Vec<String> = combat.and_then(health_line).into_iter().collect();
    let mut skills = action.map(skill_lines).unwrap_or_default();
    if let Some(action) = action {
        // In a fight they stand with the health, else with the skills.
        let part = if combat.is_some() {
            &mut health
        } else {
            &mut skills
        };
        part.extend(rate_lines(action, combat.is_some()));
    }

    let parts = [
        news.map(|age| {
            format!(
                "No news from the game for {}. This is the last it sent.",
                words(age)
            )
        })
        .into_iter()
        .collect(),
        health,
        skills,
        supplied,
        rest,
    ];

    let mut embed = Embed {
        author: character(data).map(|name| Author { name }),
        title: action.and_then(title),
        description: description(parts),
        color: Some(match (news, warned) {
            (Some(_), _) => GREY,
            (None, true) => ORANGE,
            (None, false) => GREEN,
        }),
        ..Embed::default()
    };
    if embed.author.is_none() && embed.title.is_none() && embed.description.is_none() {
        embed.description = Some(NOTHING_TO_SHOW.to_owned());
    }
    dated(embed, started, newest.fresh_at)
}

/// The game is closed, or runs with no character open.
fn away(last: Option<&LastActive>, closed: bool, started: Duration) -> Embed {
    let (title, color) = if closed {
        ("\u{1f4a4} The game is closed", GREY)
    } else {
        ("\u{1f4a4} No character is open", GREEN)
    };
    let mut lines = Vec::new();
    if let Some(last) = last {
        let seen = started.saturating_add(last.seen_at).as_secs();
        lines.push(format!("Last seen <t:{seen}:R>"));
        if let Some(activity) = &last.activity {
            lines.push(format!("Last activity: {}", escape(activity)));
        }
    }
    let embed = Embed {
        author: last
            .and_then(|last| last.character.clone())
            .map(|name| Author { name }),
        title: Some(title.to_owned()),
        description: description([lines]),
        color: Some(color),
        ..Embed::default()
    };
    dated(embed, started, last.map(|last| last.seen_at))
}

/// With the footer and the time of the last fresh snapshot, or neither.
fn dated(mut embed: Embed, started: Duration, fresh_at: Option<Duration>) -> Embed {
    if let Some(timestamp) = fresh_at.and_then(|at| wall_clock(started, at)) {
        embed.footer = Some(Footer { text: FOOTER });
        embed.timestamp = Some(timestamp);
    }
    embed
}

/// The parts that have a line, with an empty line between them.
fn description(parts: impl IntoIterator<Item = Vec<String>>) -> Option<String> {
    let mut lines = Vec::new();
    for mut part in parts.into_iter().filter(|part| !part.is_empty()) {
        if !lines.is_empty() {
            lines.push(String::new());
        }
        lines.append(&mut part);
    }
    let text = fit(&lines);
    // The limit can fall just after an empty line.
    let text = text.trim_end_matches('\n');
    (!text.is_empty()).then(|| text.to_owned())
}

/// The lines, as many whole ones from the start as Discord takes.
pub fn fit(lines: &[String]) -> String {
    let mut text = String::new();
    let mut length = 0_usize;
    for line in lines {
        let break_before = usize::from(!text.is_empty());
        length = length
            .saturating_add(break_before)
            .saturating_add(line.encode_utf16().count());
        if length > MAX_DESCRIPTION {
            break;
        }
        if break_before > 0 {
            text.push('\n');
        }
        text.push_str(line);
    }
    text
}

/// The character, for an embed's author and for the bridge's own events: without backslashes.
pub(crate) fn character(data: &Value) -> Option<String> {
    cut(data.get("character")?.as_str()?)
}

/// The emoji of a skill, by its id.
fn emoji(skill_id: Option<&str>) -> &'static str {
    match skill_id {
        Some(COMBAT) => "\u{2694}\u{fe0f}",
        Some(HUNTING) => "\u{1f3f9}",
        Some("MelvorBase:Woodcutting") => "\u{1fa93}",
        Some("MelvorBase:Fishing") => "\u{1f3a3}",
        Some("MelvorBase:Firemaking") => "\u{1f525}",
        Some("MelvorBase:Cooking") => "\u{1f373}",
        Some("MelvorBase:Mining") => "\u{26cf}\u{fe0f}",
        Some("MelvorBase:Smithing") => "\u{1f528}",
        Some("MelvorBase:Thieving") => "\u{1f9b9}",
        Some("MelvorBase:Fletching") => "\u{1fab6}",
        Some("MelvorBase:Crafting") => "\u{1f9f5}",
        Some("MelvorBase:Runecrafting") => "\u{1f52e}",
        Some("MelvorBase:Herblore") => "\u{1f9ea}",
        Some("MelvorBase:Agility") => "\u{1f3c3}",
        Some("MelvorBase:Astrology") => "\u{2728}",
        Some("MelvorBase:Beastcrafting") => "\u{1f43e}",
        _ => "\u{1f3ae}",
    }
}

/// `action.skills`, or nothing.
fn entries(action: &Value) -> &[Value] {
    let skills = action.get("skills").and_then(Value::as_array);
    skills.map(Vec::as_slice).unwrap_or_default()
}

/// The part of an id after the colon.
fn after_colon(id: &str) -> &str {
    id.split_once(':').map_or(id, |(_, rest)| rest)
}

fn skill_name(action: &Value) -> Option<String> {
    plain_skill_name(action).map(|name| escape(&name))
}

/// Without backslashes.
fn plain_skill_name(action: &Value) -> Option<String> {
    let id = action.get("skill_id")?.as_str()?;
    if id == COMBAT {
        return Some("Fighting".to_owned());
    }
    entries(action)
        .iter()
        .find(|entry| entry.get("id").and_then(Value::as_str) == Some(id))
        .and_then(|entry| entry.get("name").and_then(Value::as_str).and_then(cut))
        .or_else(|| cut(after_colon(id)))
}

fn title(action: &Value) -> Option<String> {
    if action.is_null() {
        return Some("\u{23f8}\u{fe0f} Nothing is running".to_owned());
    }
    let skill = skill_name(action);
    let target = action.get("target").and_then(shown);
    let what = match (skill, target) {
        (Some(skill), Some(target)) => format!("{skill}: {target}"),
        (Some(one), None) | (None, Some(one)) => one,
        (None, None) => return None,
    };
    let emoji = emoji(action.get("skill_id").and_then(Value::as_str));
    Some(format!("{emoji} {what}"))
}

fn skill_lines(action: &Value) -> Vec<String> {
    let entries = entries(action);
    // One skill that is the one in the title needs no name.
    let skill_id = action.get("skill_id").and_then(Value::as_str);
    let alone = entries.len() == 1
        && skill_id.is_some()
        && entries
            .first()
            .and_then(|entry| entry.get("id"))
            .and_then(Value::as_str)
            == skill_id;
    let mut readable = entries.iter().filter_map(|entry| skill(entry, alone));
    let mut lines: Vec<String> = readable.by_ref().take(MAX_SKILLS).flatten().collect();
    match readable.count() {
        0 => {}
        1 => lines.push("and 1 more skill".to_owned()),
        more => lines.push(format!("and {more} more skills")),
    }
    lines
}

/// One or two lines. None without a level, or without a name where one is needed.
fn skill(skill: &Value, alone: bool) -> Option<Vec<String>> {
    let level = number(skill, "level")?;
    let mut first = if alone {
        format!("**Level {}**", grouped(level))
    } else {
        let name = skill.get("name").and_then(shown)?;
        format!("**{name} {}**", grouped(level))
    };
    let null = |key| skill.get(key) == Some(&Value::Null);
    let capped = null("xp_into_level") && null("xp_to_next_level");
    if let Some(percent) = percent(skill) {
        first.push_str(&format!(" {} {percent}%", bar(percent)));
    }
    let mut second = Vec::new();
    if !capped
        && level < MAX_NUMBER
        && let Some(at) = time(skill, "next_level_at")
    {
        let next = grouped(level.saturating_add(1));
        second.push(format!("Level {next} <t:{at}:R>"));
    }
    if let Some(rate) = number(skill, "xp_per_hour") {
        second.push(format!("{} XP an hour", grouped(rate)));
    }
    let mut lines = vec![first];
    if !second.is_empty() {
        lines.push(second.join(". "));
    }
    Some(lines)
}

/// Actions, or kills in a fight, and gold an hour. A value that is 0 or no whole number has no line.
fn rate_lines(action: &Value, fight: bool) -> Vec<String> {
    let mut lines = Vec::new();
    if let Some(count) = number(action, "actions_per_hour").filter(|count| *count > 0) {
        let (emoji, unit) = if fight {
            ("\u{2620}\u{fe0f}", "kill")
        } else {
            ("\u{1f501}", "action")
        };
        let many = if count == 1 { "" } else { "s" };
        lines.push(format!("{emoji} {} {unit}{many} an hour", grouped(count)));
    }
    let gold = action.get("gold_per_hour").and_then(Value::as_i64);
    if let Some(gold) = gold.filter(|gold| *gold != 0 && gold.unsigned_abs() <= MAX_NUMBER) {
        let sign = if gold < 0 { "-" } else { "" };
        let amount = grouped(gold.unsigned_abs());
        lines.push(format!("\u{1fa99} {sign}{amount} gold an hour"));
    }
    lines
}

/// A full cell for each whole ten of the percent.
fn bar(percent: u128) -> String {
    let full = usize::try_from(percent / 10).map_or(BAR_CELLS, |full| full.min(BAR_CELLS));
    let empty = BAR_CELLS.saturating_sub(full);
    format!("{}{}", "\u{25b0}".repeat(full), "\u{25b1}".repeat(empty))
}

/// How far into the level, rounded down.
fn percent(skill: &Value) -> Option<u128> {
    let into = u128::from(number(skill, "xp_into_level")?);
    let left = u128::from(number(skill, "xp_to_next_level")?);
    into.checked_mul(100)?.checked_div(into.checked_add(left)?)
}

fn health_line(combat: &Value) -> Option<String> {
    let (hp, max) = (health(combat, "hp")?, health(combat, "max_hp")?);
    let (hp, max) = (grouped(hp), grouped(max));
    Some(format!("\u{2764}\u{fe0f} Health: {hp} of {max}"))
}

/// A food, ammo, rune or other thing that is used up.
struct Supply<'a> {
    id: &'a str,
    emoji: &'static str,
    name: String,
    quantity: u64,
    runs_out_at: Option<u64>,
}

/// None without an id, a name to show and a quantity.
fn supply<'a>(value: &'a Value, emoji: &'static str) -> Option<Supply<'a>> {
    let id = value.get("id")?.as_str()?;
    let name = value.get("name").and_then(shown);
    Some(Supply {
        id,
        emoji,
        name: name.or_else(|| clean(after_colon(id)))?,
        quantity: number(value, "quantity")?,
        runs_out_at: time(value, "runs_out_at"),
    })
}

/// What runs out, soonest first. `soon` is the wall-clock time up to which one gets a warning.
fn supplies(
    action: Option<&Value>,
    combat: Option<&Value>,
    soon: Option<Duration>,
    warned: &mut bool,
) -> Vec<String> {
    let mut all = Vec::new();
    if let Some(combat) = combat {
        let food = combat.get("food");
        all.extend(food.and_then(|food| supply(food, "\u{1f356}")));
        let ammo = combat.get("ammo");
        all.extend(ammo.and_then(|ammo| supply(ammo, "\u{1f3f9}")));
        let runes = combat.get("spell").and_then(|spell| spell.get("runes"));
        let runes = runes.and_then(Value::as_array).into_iter().flatten();
        all.extend(runes.filter_map(|rune| supply(rune, "\u{1f52e}")));
    }
    let skill_id = action
        .and_then(|action| action.get("skill_id"))
        .and_then(Value::as_str);
    let used = action
        .and_then(|action| action.get("supplies"))
        .and_then(Value::as_array);
    all.extend(used.into_iter().flatten().filter_map(|value| {
        let currency = value.get("kind").and_then(Value::as_str) == Some("currency");
        let emoji = match (skill_id == Some(HUNTING), currency, combat.is_some()) {
            (true, ..) => "\u{1faa4}",
            (false, true, true) => "\u{1f64f}",
            (false, true, false) => "\u{1fa99}",
            (false, false, _) => "\u{1f4e6}",
        };
        supply(value, emoji)
    }));

    // A stable sort by a key with an order of its own: those without a time last, ties as they were.
    all.sort_by_key(|supply| (supply.runs_out_at.is_none(), supply.runs_out_at));
    let mut seen = HashSet::new();
    all.retain(|supply| seen.insert(supply.id));

    let mut lines = Vec::new();
    if combat.is_some() && !all.is_empty() {
        lines.push("**Runs out first**".to_owned());
    }
    for supply in all.iter().take(MAX_SUPPLIES) {
        let low = soon.is_some_and(|soon| {
            supply.quantity == 0
                || supply
                    .runs_out_at
                    .is_some_and(|at| Duration::from_secs(at) <= soon)
        });
        *warned |= low;
        let emoji = if low { WARNING } else { supply.emoji };
        let left = grouped(supply.quantity);
        let mut line = format!("{emoji} {}: {left} left", supply.name);
        if let Some(at) = supply.runs_out_at {
            let verb = if combat.is_some() { "" } else { "runs out " };
            line.push_str(&format!(", {verb}<t:{at}:R>"));
        }
        lines.push(line);
    }
    let more = all.len().saturating_sub(MAX_SUPPLIES);
    if more > 0 {
        lines.push(format!("and {more} more"));
    }
    lines
}

fn farm(farming: &Value) -> Option<String> {
    let count = |key| number(farming, key).filter(|n| *n > 0).map(grouped);
    let mut parts: Vec<String> = [
        count("ready").map(|n| format!("**{n} ready**")),
        count("growing").map(|n| format!("{n} growing")),
        count("empty").map(|n| format!("{n} empty")),
    ]
    .into_iter()
    .flatten()
    .collect();
    if let Some(at) = time(farming, "next_ready_at") {
        parts.push(format!("next ready <t:{at}:R>"));
    }
    (!parts.is_empty()).then(|| format!("\u{1f331} Farm: {}", parts.join(", ")))
}

fn bank_line(bank: &Value, warned: &mut bool) -> Option<String> {
    let (used, max) = (number(bank, "used")?, number(bank, "max")?);
    let low = max.saturating_sub(used) <= BANK_LOW;
    *warned |= low;
    let emoji = if low { WARNING } else { "\u{1f392}" };
    let (used, max) = (grouped(used), grouped(max));
    Some(format!("{emoji} Bank: {used} of {max}"))
}

fn number(value: &Value, key: &str) -> Option<u64> {
    value.get(key)?.as_u64().filter(|n| *n <= MAX_NUMBER)
}

/// Health is a decimal number in the mod. It is rounded down.
fn health(value: &Value, key: &str) -> Option<u64> {
    let health = value.get(key)?.as_f64()?;
    let fits = health.is_finite() && health >= 0.0 && health <= MAX_NUMBER as f64;
    fits.then_some(health as u64)
}

/// With thousands separators.
fn grouped(number: u64) -> String {
    let digits = number.to_string();
    let mut text = String::new();
    for (at, digit) in digits.chars().enumerate() {
        if at > 0 && digits.len().saturating_sub(at).is_multiple_of(3) {
            text.push(',');
        }
        text.push(digit);
    }
    text
}

/// Rounded down to the largest whole unit.
fn words(age: Duration) -> String {
    let seconds = age.as_secs();
    let (size, unit) = match seconds {
        0 => return "less than a second".to_owned(),
        1..60 => (1, "second"),
        60..3600 => (60, "minute"),
        3600..86400 => (3600, "hour"),
        _ => (86400, "day"),
    };
    let count = seconds.checked_div(size).unwrap_or_default();
    let many = if count == 1 { "" } else { "s" };
    format!("{} {unit}{many}", grouped(count))
}

/// How long the game was away, in at most two units, rounded down.
pub fn time_away(age: Duration) -> String {
    let seconds = age.as_secs();
    // The size of the largest unit, and of the one below it.
    let (size, below) = match seconds {
        0..3600 => return words(age),
        3600..86400 => (3600, 60),
        _ => (86400, 3600),
    };
    let rest = seconds.checked_rem(size).unwrap_or_default();
    let mut text = words(age);
    if rest >= below {
        text.push(' ');
        text.push_str(&words(Duration::from_secs(rest)));
    }
    text
}

/// A text of the snapshot, made safe to show.
fn shown(value: &Value) -> Option<String> {
    clean(value.as_str()?)
}

/// As [`cut`], with a backslash wherever Discord could read formatting, a link, a mention or a time.
fn clean(text: &str) -> Option<String> {
    cut(text).map(|text| escape(&text))
}

fn escape(text: &str) -> String {
    let mut safe = String::new();
    for c in text.chars() {
        if c.is_ascii_punctuation() && c != '\'' && c != ',' {
            safe.push('\\');
        }
        safe.push(c);
    }
    safe
}

/// One line of at most 50 characters. None when nothing is left.
fn cut(text: &str) -> Option<String> {
    // Controls, line and paragraph separators, and the characters that turn the direction of text.
    let kept: String = text
        .chars()
        .filter(|c| {
            !c.is_control()
                && !matches!(
                    c,
                    '\u{061c}'
                        | '\u{200e}'
                        | '\u{200f}'
                        | '\u{2028}'..='\u{202e}'
                        | '\u{2066}'..='\u{2069}'
                )
        })
        .collect();
    let short: String = kept.trim().chars().take(MAX_NAME).collect();
    (!short.is_empty()).then_some(short)
}

/// A time of the mod's, in seconds since 1970.
fn time(value: &Value, key: &str) -> Option<u64> {
    seconds_since_1970(value.get(key)?.as_str()?)
}

/// `humantime` reads only `Z`, so it reads the local part as that, and the offset is taken off afterwards.
fn seconds_since_1970(text: &str) -> Option<u64> {
    if text.len() > MAX_TIME || !text.is_ascii() {
        return None;
    }
    let (local, offset) = match text.strip_suffix('Z') {
        Some(local) => (local, 0),
        None => {
            let (local, offset) = text.split_at_checked(text.len().checked_sub(6)?)?;
            (local, offset_seconds(offset)?)
        }
    };
    if !local
        .bytes()
        .all(|b| b.is_ascii_digit() || b"-:T.".contains(&b))
    {
        return None;
    }
    let time = humantime::parse_rfc3339(&format!("{local}Z")).ok()?;
    let seconds = time.duration_since(UNIX_EPOCH).ok()?.as_secs();
    let seconds = i64::try_from(seconds).ok()?.checked_sub(offset)?;
    u64::try_from(seconds).ok().filter(|seconds| *seconds > 0)
}

/// `+HH:MM` or `-HH:MM`.
fn offset_seconds(text: &str) -> Option<i64> {
    let &[sign, h, i, b':', m, n] = text.as_bytes() else {
        return None;
    };
    let two = |tens: u8, ones: u8| {
        let digit = |b: u8| char::from(b).to_digit(10);
        Some(digit(tens)?.saturating_mul(10).saturating_add(digit(ones)?))
    };
    let hours = two(h, i).filter(|hours| *hours <= 23)?;
    let minutes = two(m, n).filter(|minutes| *minutes <= 59)?;
    let seconds = i64::from(hours)
        .saturating_mul(3600)
        .saturating_add(i64::from(minutes).saturating_mul(60));
    match sign {
        b'+' => Some(seconds),
        b'-' => Some(seconds.saturating_neg()),
        _ => None,
    }
}
