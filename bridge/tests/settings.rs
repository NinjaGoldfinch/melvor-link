mod common;

use common::{MOD_TOKEN, NOTIFY_TOKEN};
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
