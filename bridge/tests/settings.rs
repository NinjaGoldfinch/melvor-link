mod common;

use common::{
    ALICE_ID, ALICE_TOKEN, BOB_TOKEN, CARD_TOKEN, MOD_TOKEN, NOTIFY_TOKEN, OWNER_ID, signing_key,
};
use ed25519_dalek::VerifyingKey;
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

const KEY: &str = "MELVOR_BRIDGE_DISCORD_PUBLIC_KEY";
const OWNER_DISCORD: &str = "MELVOR_BRIDGE_DISCORD_OWNER";
const ALICE_DISCORD: &str = "MELVOR_BRIDGE_PLAYER_ALICE_DISCORD";
const BOB_DISCORD: &str = "MELVOR_BRIDGE_PLAYER_BOB_DISCORD";
const BOB_ID: &str = "44444444444444444";

fn public_key() -> String {
    common::hex(signing_key().verifying_key().as_bytes())
}

/// Alice and bob with Discord, and these changes to it.
fn discord<'a>(
    key: &'a str,
    changes: &[(&'a str, Option<&'a str>)],
) -> Vec<(&'a str, Option<&'a str>)> {
    let mut all = changes.to_vec();
    all.extend([
        (PLAYERS, Some("alice,bob")),
        (ALICE, Some(ALICE_TOKEN)),
        (BOB, Some(BOB_TOKEN)),
        (KEY, Some(key)),
        (OWNER_DISCORD, Some(OWNER_ID)),
        (ALICE_DISCORD, Some(ALICE_ID)),
        (BOB_DISCORD, Some(BOB_ID)),
    ]);
    all
}

#[test]
fn the_discord_settings() {
    assert!(read(&[]).unwrap().discord.is_none());
    let key = public_key();
    for text in [key.clone(), key.to_ascii_uppercase()] {
        let settings = read(&discord(&text, &[])).unwrap().discord.unwrap();
        assert_eq!(settings.public_key, signing_key().verifying_key());
        let users: Vec<(u64, &str)> = settings.users.iter().map(|(id, n)| (*id, &n[..])).collect();
        assert_eq!(
            users,
            [
                (OWNER_ID.parse().unwrap(), "owner"),
                (ALICE_ID.parse().unwrap(), "alice"),
                (BOB_ID.parse().unwrap(), "bob"),
            ]
        );
    }
    // The line of a name that is not listed is not read.
    let alone = [(KEY, Some(key.as_str())), (OWNER_DISCORD, Some(OWNER_ID))];
    let mut changes = alone.to_vec();
    changes.push((ALICE_DISCORD, Some("nonsense")));
    assert_eq!(read(&changes).unwrap().discord.unwrap().users.len(), 1);
    assert!(read(&[(ALICE_DISCORD, Some(ALICE_ID))]).is_ok());
    for id in ["1", "18446744073709551615"] {
        let mut changes = alone.to_vec();
        changes[1].1 = Some(id);
        assert!(read(&changes).is_ok(), "{id}");
    }
}

#[test]
fn bad_public_keys() {
    let key = public_key();
    for bad in [
        "",
        &key[..62],
        &format!("{key}00"),
        &format!("zz{}", &key[2..]),
        &format!(" {}", &key[1..]),
        // Not a point of the curve.
        &format!("02{}", "0".repeat(62)),
    ] {
        refused_as(&discord(bad, &[]), KEY);
    }
}

/// Keys under which a signature can be made up.
#[test]
fn weak_public_keys() {
    let zeros = "0".repeat(62);
    for weak in [
        format!("01{zeros}"),
        format!("00{zeros}"),
        format!("ec{}7f", "f".repeat(60)),
        "c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a".to_owned(),
    ] {
        let bytes: Vec<u8> = (0..32)
            .map(|at| u8::from_str_radix(&weak[at * 2..at * 2 + 2], 16).unwrap())
            .collect();
        // It is a key, and only its weakness refuses it.
        let parsed = VerifyingKey::from_bytes(&bytes.try_into().unwrap()).unwrap();
        assert!(parsed.is_weak());
        refused_as(&discord(&weak, &[]), KEY);
    }
}

#[test]
fn every_player_needs_an_id_of_their_own() {
    let key = public_key();
    for variable in [OWNER_DISCORD, ALICE_DISCORD, BOB_DISCORD] {
        for bad in [
            None,
            Some(""),
            Some("00000000000000000"),
            Some("011111111111111111"),
            Some("+11111111111111111"),
            Some("-11111111111111111"),
            Some(" 11111111111111111"),
            Some("1111111111111111a"),
            Some("18446744073709551616"),
            Some("111111111111111111111"),
        ] {
            refused_as(&discord(&key, &[(variable, bad)]), variable);
        }
    }
    // The later of the two is named.
    refused_as(
        &discord(&key, &[(ALICE_DISCORD, Some(OWNER_ID))]),
        ALICE_DISCORD,
    );
    refused_as(
        &discord(&key, &[(BOB_DISCORD, Some(ALICE_ID))]),
        BOB_DISCORD,
    );
}

#[test]
fn no_id_without_the_public_key() {
    refused_as(&[(OWNER_DISCORD, Some(OWNER_ID))], OWNER_DISCORD);
    refused_as(
        &[
            (PLAYERS, Some("alice")),
            (ALICE, Some(ALICE_TOKEN)),
            (ALICE_DISCORD, Some(ALICE_ID)),
        ],
        ALICE_DISCORD,
    );
}

const CARD: &str = "MELVOR_BRIDGE_CARD_TOKEN";
const CARD_LISTEN: &str = "MELVOR_BRIDGE_CARD_LISTEN";
const LISTEN: &str = "MELVOR_BRIDGE_LISTEN";

#[test]
fn the_card_is_off_by_default() {
    assert!(read(&[]).unwrap().card.is_none());
    let card = read(&[(CARD, Some(CARD_TOKEN))]).unwrap().card.unwrap();
    assert!(card.token.matches(&Token::new(CARD_TOKEN)));
    assert_eq!(card.listen.to_string(), "127.0.0.1:8791");
    let settings = read(&[(CARD, Some(CARD_TOKEN)), (CARD_LISTEN, Some("[::1]:9001"))]).unwrap();
    assert_eq!(
        settings.card.as_ref().unwrap().listen.to_string(),
        "[::1]:9001"
    );
    assert!(!format!("{settings:?}").contains(CARD_TOKEN));
}

#[test]
fn a_bad_token_for_the_card() {
    let odd = format!("{} ", "a".repeat(40));
    for bad in [
        "",
        &"a".repeat(31),
        &"a".repeat(1025),
        "example-token-not-real",
        &odd,
    ] {
        refused_as(&[(CARD, Some(bad))], CARD);
    }
    assert_eq!(read(&[(CARD, Some(""))]).unwrap_err().reason, "is empty");
}

#[test]
fn the_cards_token_is_no_other_one() {
    let alice = [(PLAYERS, Some("alice")), (ALICE, Some(ALICE_TOKEN))];
    for other in [MOD_TOKEN, NOTIFY_TOKEN, ALICE_TOKEN] {
        let mut changes = alice.to_vec();
        changes.push((CARD, Some(other)));
        refused_as(&changes, CARD);
    }
}

#[test]
fn the_cards_listener_is_on_loopback() {
    for bad in [
        "0.0.0.0:8791",
        "[::]:8791",
        "10.0.0.1:8791",
        "localhost:8791",
        "127.0.0.1",
        "",
    ] {
        refused_as(
            &[(CARD, Some(CARD_TOKEN)), (CARD_LISTEN, Some(bad))],
            CARD_LISTEN,
        );
    }
    let empty = read(&[(CARD, Some(CARD_TOKEN)), (CARD_LISTEN, Some(""))]);
    assert_eq!(empty.unwrap_err().reason, "is empty");
}

#[test]
fn the_cards_listener_is_not_the_first_one() {
    let token = (CARD, Some(CARD_TOKEN));
    refused_as(&[token, (CARD_LISTEN, Some("127.0.0.1:8790"))], CARD_LISTEN);
    refused_as(
        &[
            token,
            (LISTEN, Some("[::1]:9000")),
            (CARD_LISTEN, Some("[::1]:9000")),
        ],
        CARD_LISTEN,
    );
    // The default collides.
    refused_as(&[token, (LISTEN, Some("127.0.0.1:8791"))], CARD_LISTEN);
    // Without the card nothing is new.
    let settings = read(&[(LISTEN, Some("127.0.0.1:8791"))]).unwrap();
    assert!(settings.card.is_none());
}

#[test]
fn no_address_for_the_card_without_its_token() {
    for value in ["127.0.0.1:8791", "nonsense"] {
        refused_as(&[(CARD_LISTEN, Some(value))], CARD_LISTEN);
    }
    let empty = read(&[(CARD_LISTEN, Some(""))]);
    assert_eq!(empty.unwrap_err().reason, "is empty");
}
