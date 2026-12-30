//! What `/status` says of a player's newest snapshot, as plain code that takes the time as a value.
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
use serde_json::Value;
use std::time::{Duration, UNIX_EPOCH};

/// Discord's limit for an embed's description. It is counted here in UTF-16 units, which is never fewer
/// than the characters.
pub const MAX_DESCRIPTION: usize = 4096;
/// A snapshot older than this is told as old news.
const FRESH_FOR: Duration = Duration::from_secs(30);
const MAX_SKILLS: usize = 10;
const MAX_NAME: usize = 50;
/// A larger number, or one below 0, counts as missing.
const MAX_NUMBER: u64 = 999_999_999_999_999;
const MAX_TIME: usize = 64;

pub fn text(newest: Option<&Newest>, connected: bool, now: Duration) -> String {
    let Some(newest) = newest else {
        return "Nothing has come from the game since the bridge started.".to_owned();
    };
    let data = &newest.data;
    if data.is_null() {
        return if connected {
            "The game is running, but no character is open.".to_owned()
        } else {
            "The game is not connected.".to_owned()
        };
    }
    let age = newest.fresh_at.map(|at| now.saturating_sub(at));
    let mut lines = Vec::new();
    if let Some(age) = age.filter(|age| !connected || *age > FRESH_FOR) {
        lines.push(format!(
            "No news from the game for {}. This is the last it sent.",
            words(age)
        ));
    }
    if let Some(character) = data.get("character").and_then(shown) {
        lines.push(format!("**{character}**"));
    }
    activity(data, &mut lines);
    if let Some(combat) = data.get("combat") {
        fight(combat, &mut lines);
    }
    if let Some(farming) = data.get("farming") {
        lines.extend(plots(farming));
    }
    let attention = data.get("ranching").and_then(|r| r.get("needs_attention"));
    if attention.and_then(Value::as_bool) == Some(true) {
        lines.push("Ranching: needs attention".to_owned());
    }
    if let Some(bank) = data.get("bank")
        && let (Some(used), Some(max)) = (number(bank, "used"), number(bank, "max"))
    {
        lines.push(format!("Bank: {} of {}", grouped(used), grouped(max)));
    }
    if let Some(age) = age {
        lines.push(format!("Updated {} ago.", words(age)));
    }
    fit(&lines)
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

fn activity(data: &Value, lines: &mut Vec<String>) {
    let Some(action) = data.get("action") else {
        return;
    };
    if action.is_null() {
        lines.push("Nothing is running.".to_owned());
        return;
    }
    if let Some(target) = action.get("target").and_then(shown) {
        lines.push(format!("Doing: {target}"));
    }
    let Some(skills) = action.get("skills").and_then(Value::as_array) else {
        return;
    };
    let mut readable = skills.iter().filter_map(skill);
    lines.extend(readable.by_ref().take(MAX_SKILLS));
    match readable.count() {
        0 => {}
        1 => lines.push("and 1 more skill".to_owned()),
        more => lines.push(format!("and {more} more skills")),
    }
}

/// None without a name and a level.
fn skill(skill: &Value) -> Option<String> {
    let name = skill.get("name").and_then(shown)?;
    let level = number(skill, "level")?;
    let mut line = format!("**{name}**: level {}", grouped(level));
    let null = |key| skill.get(key) == Some(&Value::Null);
    let capped = null("xp_into_level") && null("xp_to_next_level");
    if let Some(percent) = percent(skill) {
        line.push_str(&format!(", {percent}% to the next"));
    }
    if let Some(rate) = number(skill, "xp_per_hour") {
        line.push_str(&format!(", {} XP an hour", grouped(rate)));
    }
    if !capped && let Some(at) = time(skill, "next_level_at") {
        line.push_str(&format!(", next level <t:{at}:R>"));
    }
    Some(line)
}

/// How far into the level, rounded down.
fn percent(skill: &Value) -> Option<u128> {
    let into = u128::from(number(skill, "xp_into_level")?);
    let left = u128::from(number(skill, "xp_to_next_level")?);
    into.checked_mul(100)?.checked_div(into.checked_add(left)?)
}

fn fight(combat: &Value, lines: &mut Vec<String>) {
    if let (Some(hp), Some(max)) = (health(combat, "hp"), health(combat, "max_hp")) {
        lines.push(format!("Health: {} of {}", grouped(hp), grouped(max)));
    }
    for (label, key) in [("Food", "food"), ("Ammo", "ammo")] {
        if let Some((supply, at)) = combat.get(key).and_then(supply) {
            lines.push(supply_line(label, &supply, at));
        }
    }
    let runes = combat.get("spell").and_then(|spell| spell.get("runes"));
    let first = runes
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .filter_map(supply)
        .filter_map(|(rune, at)| Some((rune, at?)))
        .min_by_key(|(_, at)| *at);
    if let Some((rune, at)) = first {
        lines.push(supply_line("Rune", &rune, Some(at)));
    }
}

/// A food, ammo or rune: what it is and how many are left, and when it runs out.
fn supply(value: &Value) -> Option<(String, Option<u64>)> {
    let id = value.get("id")?.as_str()?;
    let name = clean(id.split_once(':').map_or(id, |(_, rest)| rest))?;
    let quantity = number(value, "quantity")?;
    let left = format!("{name}, {} left", grouped(quantity));
    Some((left, time(value, "runs_out_at")))
}

fn supply_line(label: &str, supply: &str, at: Option<u64>) -> String {
    match at {
        Some(at) => format!("{label}: {supply}, runs out <t:{at}:R>"),
        None => format!("{label}: {supply}"),
    }
}

fn plots(farming: &Value) -> Option<String> {
    let mut parts: Vec<String> = ["ready", "growing", "empty"]
        .into_iter()
        .filter_map(|key| Some(format!("{} {key}", grouped(number(farming, key)?))))
        .collect();
    if let Some(at) = time(farming, "next_ready_at") {
        parts.push(format!("next ready <t:{at}:R>"));
    }
    (!parts.is_empty()).then(|| format!("Farming: {}", parts.join(", ")))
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

/// A text of the snapshot, made safe to show.
fn shown(value: &Value) -> Option<String> {
    clean(value.as_str()?)
}

/// One line of at most 50 characters, in which Discord reads no formatting, link, mention or time. None when
/// nothing is left.
fn clean(text: &str) -> Option<String> {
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
    let mut safe = String::new();
    for c in kept.trim().chars().take(MAX_NAME) {
        if c.is_ascii_punctuation() && c != '\'' && c != ',' {
            safe.push('\\');
        }
        safe.push(c);
    }
    (!safe.is_empty()).then_some(safe)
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
