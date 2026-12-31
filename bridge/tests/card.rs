//! What `GET /card` answers, as plain code, from made-up requests and made-up time.

mod common;

use axum::http::{HeaderMap, HeaderValue, Method, StatusCode, header};
use common::{
    ALICE_TOKEN, CARD_TOKEN, MOD_TOKEN, NOTIFY_TOKEN, check_embed, marked_snapshot, markers,
};
use melvor_bridge::Token;
use melvor_bridge::card::{WRONG_TOKEN, answer};
use melvor_bridge::discord::Answer;
use melvor_bridge::players::{Players, Roster};
use melvor_bridge::settings::PlayerToken;
use serde_json::Value;
use std::time::Duration;

const NOW: Duration = Duration::from_secs(100);

struct Rig {
    roster: Roster,
    players: Players,
}

impl Rig {
    fn new() -> Rig {
        let alice = PlayerToken {
            name: "alice".to_owned(),
            token: Token::new(ALICE_TOKEN),
        };
        let roster = Roster::new(Token::new(MOD_TOKEN), vec![alice]);
        let started = Duration::from_secs(1_798_478_901);
        let players = Players::new(&roster, Duration::from_secs(300), started);
        Rig { roster, players }
    }

    fn snapshot(&mut self, name: &str, data: Value) {
        let player = self.roster.by_name(name).unwrap();
        let connection = self.players.hello(player, NOW);
        self.players.on_snapshot(connection, NOW, data).unwrap();
    }

    fn send(&self, method: Method, headers: &HeaderMap) -> Answer {
        let token = Token::new(CARD_TOKEN);
        answer(&token, &method, headers, &self.roster, &self.players, NOW)
    }

    fn get(&self) -> Answer {
        self.send(Method::GET, &authorization(&format!("Bearer {CARD_TOKEN}")))
    }
}

fn authorization(value: &str) -> HeaderMap {
    let mut headers = HeaderMap::new();
    headers.insert(header::AUTHORIZATION, HeaderValue::from_str(value).unwrap());
    headers
}

#[test]
fn every_fault_of_the_token_is_401() {
    let mut rig = Rig::new();
    rig.snapshot("owner", marked_snapshot("Owner"));
    let right = format!("Bearer {CARD_TOKEN}");
    let mut doubled = authorization(&right);
    doubled.append(
        header::AUTHORIZATION,
        HeaderValue::from_str(&right).unwrap(),
    );
    let mut unreadable = HeaderMap::new();
    let bytes = HeaderValue::from_bytes(b"Bearer \xff").unwrap();
    unreadable.insert(header::AUTHORIZATION, bytes);
    let mut faults = vec![HeaderMap::new(), doubled, unreadable];
    for value in [
        "",
        "Bearer",
        "Bearer ",
        CARD_TOKEN,
        &format!("bearer {CARD_TOKEN}"),
        &format!("Basic {CARD_TOKEN}"),
        &format!("Bearer  {CARD_TOKEN}"),
        &format!("{right}x"),
        &right[..right.len() - 1],
        &format!("Bearer {MOD_TOKEN}"),
        &format!("Bearer {ALICE_TOKEN}"),
        &format!("Bearer {NOTIFY_TOKEN}"),
    ] {
        faults.push(authorization(value));
    }
    for headers in faults {
        let answer = rig.send(Method::GET, &headers);
        assert_eq!(answer.status, StatusCode::UNAUTHORIZED, "{headers:?}");
        assert_eq!(answer.body, None);
        assert_eq!(answer.line, Some(WRONG_TOKEN));
    }
}

#[test]
fn a_browser_and_another_method() {
    let mut rig = Rig::new();
    rig.snapshot("owner", marked_snapshot("Owner"));
    let right = authorization(&format!("Bearer {CARD_TOKEN}"));
    for origin in ["http://example.com", "null", ""] {
        for mut headers in [right.clone(), HeaderMap::new()] {
            headers.insert(header::ORIGIN, HeaderValue::from_str(origin).unwrap());
            let answer = rig.send(Method::GET, &headers);
            assert_eq!(answer.status, StatusCode::FORBIDDEN);
            assert_eq!((answer.body, answer.line), (None, None));
        }
    }
    for method in [Method::POST, Method::PUT, Method::DELETE, Method::HEAD] {
        let answer = rig.send(method, &right);
        assert_eq!(answer.status, StatusCode::METHOD_NOT_ALLOWED);
        assert_eq!((answer.body, answer.line), (None, None));
    }
}

#[test]
fn nothing_until_the_owners_first_snapshot() {
    let mut rig = Rig::new();
    let answer = rig.get();
    assert_eq!(answer.status, StatusCode::NO_CONTENT);
    assert_eq!((answer.body, answer.line), (None, None));

    rig.snapshot("alice", marked_snapshot("Alice"));
    assert_eq!(rig.get().status, StatusCode::NO_CONTENT);

    rig.snapshot("owner", marked_snapshot("Owner"));
    let answer = rig.get();
    assert_eq!((answer.status, answer.line), (StatusCode::OK, None));
    let body = answer.body.unwrap();
    check_embed(&serde_json::from_str(&body).unwrap());
    for marker in markers("Owner") {
        assert!(body.contains(&marker), "{marker}: {body}");
    }
    for marker in markers("Alice") {
        assert!(!body.contains(&marker), "{marker}");
    }
}

#[test]
fn a_null_first_snapshot_is_something_from_the_game() {
    let mut rig = Rig::new();
    rig.snapshot("owner", Value::Null);
    let answer = rig.get();
    assert_eq!(answer.status, StatusCode::OK);
    assert!(answer.body.unwrap().contains("No character is open"));
}
