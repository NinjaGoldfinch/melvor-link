mod common;

use common::{BOT_TOKEN, CARD_TOKEN, CHANNEL};
use melvor_bot::settings::Settings;
use std::collections::HashMap;
use std::ffi::OsString;
use std::os::unix::ffi::OsStringExt;

fn good() -> HashMap<&'static str, OsString> {
    [
        ("MELVOR_BOT_DISCORD_TOKEN", BOT_TOKEN),
        ("MELVOR_BOT_CHANNEL", CHANNEL),
        ("MELVOR_BOT_CARD_URL", "http://127.0.0.1:8791/card"),
        ("MELVOR_BOT_CARD_TOKEN", CARD_TOKEN),
        ("STATE_DIRECTORY", "/var/lib/melvor-bot"),
    ]
    .into_iter()
    .map(|(name, value)| (name, OsString::from(value)))
    .collect()
}

fn read(set: &HashMap<&str, OsString>) -> Result<Settings, String> {
    Settings::read(|name| set.get(name).cloned()).map_err(|error| error.to_string())
}

#[test]
fn good_settings() {
    let settings = read(&good()).unwrap();
    assert_eq!(settings.listen.to_string(), "127.0.0.1:8792");
    assert_eq!(settings.channel.to_string(), CHANNEL);
    assert_eq!(settings.card.address.to_string(), "127.0.0.1:8791");
    assert_eq!(settings.card.path, "/card");
    assert_eq!(settings.bot.header(), format!("Bot {BOT_TOKEN}").as_str());
    assert_eq!(
        settings.card.authorization,
        format!("Bearer {CARD_TOKEN}").as_str()
    );
    let shown = format!("{settings:?}");
    assert!(
        !shown.contains(BOT_TOKEN) && !shown.contains(CARD_TOKEN),
        "{shown}"
    );
}

#[test]
fn wrong_settings_name_the_variable_and_no_value() {
    let long = "a".repeat(1025);
    let token: &[&str] = &[
        "",
        "example-token-not-real",
        "short-secret",
        &long,
        "made-up token with a space 00000000000",
    ];
    let cases: &[(&str, &[&str])] = &[
        ("MELVOR_BOT_DISCORD_TOKEN", token),
        ("MELVOR_BOT_CARD_TOKEN", token),
        (
            "MELVOR_BOT_CHANNEL",
            &[
                "",
                "0",
                "012",
                "12a",
                "-1",
                "18446744073709551616",
                "1/../2",
            ],
        ),
        (
            "MELVOR_BOT_CARD_URL",
            &[
                "",
                "https://127.0.0.1:1/card",
                "http://10.0.0.1:8791/card",
                "http://localhost:8791/card",
                "http://user@127.0.0.1:1/card",
                "http://127.0.0.1:1/card?x=1",
                "http://127.0.0.1:0/card",
            ],
        ),
        (
            "MELVOR_BOT_LISTEN",
            &["", "0.0.0.0:8792", "8792", "localhost:1"],
        ),
        ("STATE_DIRECTORY", &["", "relative/path", "/one:/two"]),
    ];
    for (name, values) in cases {
        for value in *values {
            let mut set = good();
            set.insert(name, OsString::from(value));
            let error = read(&set).expect_err(value);
            assert!(error.starts_with(name), "{error}");
            assert!(value.len() < 4 || !error.contains(value), "{error}");
        }
        let mut set = good();
        set.insert(name, OsString::from_vec(vec![0xFF]));
        assert!(read(&set).expect_err(name).starts_with(name));
        set.remove(name);
        match read(&set) {
            Err(error) => assert_eq!(error, format!("{name} is missing")),
            Ok(_) => assert_eq!(*name, "MELVOR_BOT_LISTEN"),
        }
    }
}

#[test]
fn the_two_tokens_differ() {
    let mut set = good();
    set.insert("MELVOR_BOT_CARD_TOKEN", BOT_TOKEN.into());
    let error = read(&set).unwrap_err();
    assert!(error.starts_with("MELVOR_BOT_CARD_TOKEN"));
    assert!(!error.contains(BOT_TOKEN));
}
