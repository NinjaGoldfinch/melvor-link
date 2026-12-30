mod common;

use common::{ALICE_TOKEN, BOB_TOKEN, MOD_TOKEN, NOTIFY_TOKEN};
use melvor_bridge::Token;
use melvor_bridge::settings::{Settings, SettingsError};
use std::ffi::OsString;
use std::time::Duration;

const URL: &str = "http://127.0.0.1:8490/v1/events";

fn read(changes: &[(&str, Option<&str>)]) -> Result<Settings, SettingsError> {
    Settings::read(|name| {
        if let Some((_, value)) = changes.iter().find(|(n, _)| *n == name) {
            return value.map(OsString::from);
        }
        match name {
            "MELVOR_BRIDGE_TOKEN" => Some(MOD_TOKEN.into()),
            "MELVOR_BRIDGE_NOTIFY_TOKEN" => Some(NOTIFY_TOKEN.into()),
            "MELVOR_BRIDGE_NOTIFY_URL" => Some(URL.into()),
            _ => None,
        }
    })
}

#[track_caller]
fn refused(name: &str, value: Option<&str>) {
    let error = read(&[(name, value)]).expect_err("accepted");
    assert_eq!(error.variable, name);
    for text in [error.to_string(), format!("{error:?}")] {
        assert!(text.contains(name));
        assert!(!text.contains(MOD_TOKEN) && !text.contains(NOTIFY_TOKEN));
        if let Some(value) = value.filter(|v| v.len() > 3) {
            assert!(!text.contains(value), "the value is in the error");
        }
    }
}

#[test]
fn the_defaults() {
    let settings = read(&[]).unwrap();
    assert_eq!(settings.listen.to_string(), "127.0.0.1:8790");
    assert_eq!(settings.gone_after, Duration::from_secs(300));
    assert!(settings.token.matches(&Token::new(MOD_TOKEN)));
    assert_eq!(settings.notify.address.to_string(), "127.0.0.1:8490");
    assert_eq!(settings.notify.path.to_string(), "/v1/events");
    assert_eq!(settings.notify.host, "127.0.0.1:8490");
    assert_eq!(
        settings.notify.authorization.to_str().unwrap(),
        format!("Bearer {NOTIFY_TOKEN}")
    );
}

#[test]
fn no_token_is_in_debug_output() {
    let debug = format!("{:?}", read(&[]).unwrap());
    assert!(!debug.contains(MOD_TOKEN) && !debug.contains(NOTIFY_TOKEN));
}

#[test]
fn the_required_ones() {
    for name in [
        "MELVOR_BRIDGE_TOKEN",
        "MELVOR_BRIDGE_NOTIFY_TOKEN",
        "MELVOR_BRIDGE_NOTIFY_URL",
    ] {
        refused(name, None);
        refused(name, Some(""));
    }
}

#[test]
fn bad_tokens() {
    for name in ["MELVOR_BRIDGE_TOKEN", "MELVOR_BRIDGE_NOTIFY_TOKEN"] {
        refused(name, Some(&"a".repeat(31)));
        refused(name, Some(&"a".repeat(1025)));
        refused(name, Some("example-token-not-real"));
        for odd in [' ', '"', '\'', '$', '\\', '\n', 'é'] {
            refused(name, Some(&format!("{}{odd}", "a".repeat(40))));
        }
    }
    let longest = "a".repeat(1024);
    for good in ["abcDEF012-._~+/=abcDEF012-._~+/=", &longest] {
        assert!(read(&[("MELVOR_BRIDGE_TOKEN", Some(good))]).is_ok());
    }
    refused("MELVOR_BRIDGE_NOTIFY_TOKEN", Some(MOD_TOKEN));
}

#[test]
fn the_notify_address_is_http_to_loopback() {
    let name = "MELVOR_BRIDGE_NOTIFY_URL";
    for bad in [
        "https://127.0.0.1:8490/v1/events",
        "ws://127.0.0.1:8490/v1/events",
        "http://localhost:8490/v1/events",
        "http://192.168.1.2:8490/v1/events",
        "http://[::2]:8490/v1/events",
        "http://user@127.0.0.1:8490/v1/events",
        "http://127.0.0.1:8490/v1/events?a=b",
        "http://127.0.0.1:8490/v1/events#a",
        "http://127.0.0.1:8490/v1/ events",
        "http://127.0.0.1:0/v1/events",
        "http://127.0.0.1:99999/v1/events",
        "http:///v1/events",
    ] {
        refused(name, Some(bad));
    }
    for good in [
        "http://127.8.9.1:1/v1/events",
        "http://[::1]:8490/v1/events",
        "http://127.0.0.1/v1/events",
        "http://[::1]",
    ] {
        assert!(read(&[(name, Some(good))]).is_ok(), "{good}");
    }
}

#[test]
fn the_listener_is_on_loopback() {
    let name = "MELVOR_BRIDGE_LISTEN";
    for bad in [
        "0.0.0.0:8790",
        "[::]:8790",
        "10.0.0.1:8790",
        "localhost:8790",
        "127.0.0.1",
        "",
    ] {
        refused(name, Some(bad));
    }
    assert!(read(&[(name, Some("[::1]:9000"))]).is_ok());
}

#[test]
fn gone_after_is_120_to_86400() {
    let name = "MELVOR_BRIDGE_GONE_SECONDS";
    for bad in ["119", "86401", "-1", "300.5", "five", ""] {
        refused(name, Some(bad));
    }
    for good in [120, 86400] {
        let text = good.to_string();
        let settings = read(&[(name, Some(&text))]).unwrap();
        assert_eq!(settings.gone_after, Duration::from_secs(good));
    }
}

const PLAYERS: &str = "MELVOR_BRIDGE_PLAYERS";
const ALICE: &str = "MELVOR_BRIDGE_PLAYER_ALICE_TOKEN";
const BOB: &str = "MELVOR_BRIDGE_PLAYER_BOB_TOKEN";

/// Settings with this list and a token for every name in it.
fn with_list(list: &str) -> Result<Settings, SettingsError> {
    let tokens: Vec<(String, String)> = list
        .split(',')
        .enumerate()
        .map(|(number, name)| {
            let variable = format!("MELVOR_BRIDGE_PLAYER_{}_TOKEN", name.to_ascii_uppercase());
            (variable, format!("made-up-player-token-{number:020}"))
        })
        .collect();
    let mut changes = vec![(PLAYERS, Some(list))];
    for (variable, token) in &tokens {
        changes.push((variable, Some(token)));
    }
    read(&changes)
}

/// The error names `variable` and holds neither a token nor a listed text.
#[track_caller]
fn refused_as(changes: &[(&str, Option<&str>)], variable: &str) {
    let error = read(changes).expect_err("accepted");
    assert_eq!(error.variable, variable);
    for text in [error.to_string(), format!("{error:?}")] {
        for (_, value) in changes {
            if let Some(value) = value.filter(|v| v.len() > 3) {
                assert!(!text.contains(value), "a value is in the error");
            }
        }
        for token in [MOD_TOKEN, NOTIFY_TOKEN, ALICE_TOKEN, BOB_TOKEN] {
            assert!(!text.contains(token));
        }
    }
}

#[test]
fn without_a_list_there_is_only_the_owner() {
    assert!(read(&[]).unwrap().players.is_empty());
    // A token of a name that is not listed is not read.
    let settings = read(&[(ALICE, Some("short"))]).unwrap();
    assert!(settings.players.is_empty());
}

#[test]
fn one_name_and_its_token() {
    let settings = read(&[(PLAYERS, Some("alice")), (ALICE, Some(ALICE_TOKEN))]).unwrap();
    assert_eq!(settings.players.len(), 1);
    assert_eq!(settings.players[0].name, "alice");
    assert!(settings.players[0].token.matches(&Token::new(ALICE_TOKEN)));
    let debug = format!("{settings:?}");
    assert!(!debug.contains(ALICE_TOKEN) && !debug.contains(MOD_TOKEN));
}

#[test]
fn at_most_15_names_of_at_most_16_characters() {
    let names: Vec<String> = (1..=16).map(|n| format!("p{n}")).collect();
    let settings = with_list(&names[..15].join(",")).unwrap();
    assert_eq!(settings.players.len(), 15);
    assert_eq!(settings.players[14].name, "p15");
    assert_eq!(with_list(&names.join(",")).unwrap_err().variable, PLAYERS);
    assert!(with_list("a234567890123456").is_ok());
    refused_as(&[(PLAYERS, Some("a2345678901234567"))], PLAYERS);
}

#[test]
fn names_that_are_refused() {
    for list in [
        "",
        "alice,alice",
        "alice,bob,alice",
        "owner",
        "alice,owner",
        "Alice",
        "ALICE",
        "alice, bob",
        "alice ",
        "1alice",
        "al_ice",
        "álice",
        "alice,,bob",
        "alice,",
        ",alice",
    ] {
        let changes = [
            (PLAYERS, Some(list)),
            (ALICE, Some(ALICE_TOKEN)),
            (BOB, Some(BOB_TOKEN)),
        ];
        refused_as(&changes, PLAYERS);
    }
}

#[test]
fn a_listed_player_needs_a_good_token() {
    let short = "a".repeat(31);
    for bad in [
        None,
        Some(""),
        Some(short.as_str()),
        Some("example-token-not-real"),
    ] {
        refused_as(&[(PLAYERS, Some("alice")), (ALICE, bad)], ALICE);
    }
}

#[test]
fn no_token_is_used_twice() {
    let list = (PLAYERS, Some("alice,bob"));
    let alice = (ALICE, Some(ALICE_TOKEN));
    refused_as(
        &[("MELVOR_BRIDGE_NOTIFY_TOKEN", Some(MOD_TOKEN))],
        "MELVOR_BRIDGE_NOTIFY_TOKEN",
    );
    for other in [MOD_TOKEN, NOTIFY_TOKEN] {
        refused_as(&[list, (ALICE, Some(other)), (BOB, Some(BOB_TOKEN))], ALICE);
        refused_as(&[list, alice, (BOB, Some(other))], BOB);
    }
    refused_as(&[list, alice, (BOB, Some(ALICE_TOKEN))], BOB);
}
