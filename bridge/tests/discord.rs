//! What `/discord` answers, from made-up requests that are signed with a made-up key.

mod common;

use axum::http::{HeaderMap, HeaderValue, StatusCode};
use common::{
    ALICE_ID, ALICE_TOKEN, MOD_TOKEN, OWNER_ID, SIGNED_AT, answer_text, command, marked_snapshot,
    markers, sign, signing_key,
};
use ed25519_dalek::{Signer, SigningKey, VerifyingKey};
use melvor_bridge::Token;
use melvor_bridge::discord::{
    ANSWERED, Answer, NOT_SET_UP, SIGNATURE, TIMESTAMP, UNKNOWN_USER, WRONG_SIGNATURE, answer,
};
use melvor_bridge::players::{Connection, Players, Roster};
use melvor_bridge::settings::{Discord, PlayerToken};
use serde_json::{Value, json};
use std::time::Duration;

const UNKNOWN_ID: &str = "333333333333333333";

struct Rig {
    discord: Discord,
    roster: Roster,
    players: Players,
    now: Duration,
}

impl Rig {
    fn new() -> Rig {
        let alice = PlayerToken {
            name: "alice".to_owned(),
            token: Token::new(ALICE_TOKEN),
        };
        let roster = Roster::new(Token::new(MOD_TOKEN), vec![alice]);
        let players = Players::new(&roster, Duration::from_secs(300), Duration::ZERO);
        let id = |text: &str| text.parse().unwrap();
        Rig {
            discord: Discord {
                public_key: signing_key().verifying_key(),
                users: vec![
                    (id(OWNER_ID), "owner".to_owned()),
                    (id(ALICE_ID), "alice".to_owned()),
                ],
            },
            roster,
            players,
            now: Duration::from_secs(100),
        }
    }

    fn connect(&mut self, name: &str) -> Connection {
        let player = self.roster.by_name(name).unwrap();
        self.players.hello(player, self.now)
    }

    fn snapshot(&mut self, connection: Connection, data: Value) {
        self.players
            .on_snapshot(connection, self.now, data)
            .unwrap();
    }

    fn send(&self, headers: &HeaderMap, body: &[u8]) -> Answer {
        let Rig {
            discord,
            roster,
            players,
            now,
        } = self;
        answer(discord, headers, body, roster, players, *now)
    }

    /// With a right signature.
    fn signed(&self, body: &[u8]) -> Answer {
        self.send(&headers(&sign(SIGNED_AT, body), SIGNED_AT), body)
    }

    /// The whole body that answers a command.
    fn whole(&self, command: &Value) -> String {
        let answer = self.signed(command.to_string().as_bytes());
        assert_eq!(answer.status, StatusCode::OK);
        let body = answer.body.unwrap();
        answer_text(&body);
        body
    }

    /// The text that answers a command.
    fn ask(&self, command: &Value) -> String {
        answer_text(&self.whole(command))
    }
}

fn headers(signature: &str, timestamp: &str) -> HeaderMap {
    let mut headers = HeaderMap::new();
    headers.insert(SIGNATURE, HeaderValue::from_str(signature).unwrap());
    headers.insert(TIMESTAMP, HeaderValue::from_str(timestamp).unwrap());
    headers
}

#[track_caller]
fn unauthorised(rig: &Rig, headers: &HeaderMap, body: &[u8]) {
    let answer = rig.send(headers, body);
    assert_eq!(answer.status, StatusCode::UNAUTHORIZED);
    assert_eq!(answer.body, None);
    assert_eq!(answer.line, Some(WRONG_SIGNATURE));
}

#[test]
fn every_fault_of_the_signature_is_401() {
    let rig = Rig::new();
    for body in [&br#"{"type":1}"#[..], b"{ nonsense"] {
        let right = sign(SIGNED_AT, body);
        assert_ne!(
            rig.send(&headers(&right, SIGNED_AT), body).status,
            StatusCode::UNAUTHORIZED
        );
        let upper = right.to_ascii_uppercase();
        assert_ne!(
            rig.send(&headers(&upper, SIGNED_AT), body).status,
            StatusCode::UNAUTHORIZED
        );

        let mut changed = body.to_vec();
        changed.push(b' ');
        unauthorised(&rig, &headers(&right, SIGNED_AT), &changed);
        unauthorised(&rig, &headers(&right, "1798507201"), body);
        let message = [SIGNED_AT.as_bytes(), body].concat();
        let other = SigningKey::from_bytes(&[8; 32]).sign(&message);
        unauthorised(
            &rig,
            &headers(&common::hex(&other.to_bytes()), SIGNED_AT),
            body,
        );
        // Body then timestamp is not what Discord signs.
        let swapped = [body, SIGNED_AT.as_bytes()].concat();
        let swapped = common::hex(&signing_key().sign(&swapped).to_bytes());
        unauthorised(&rig, &headers(&swapped, SIGNED_AT), body);

        for name in [SIGNATURE, TIMESTAMP] {
            let mut missing = headers(&right, SIGNED_AT);
            missing.remove(name);
            unauthorised(&rig, &missing, body);
            let mut twice = headers(&right, SIGNED_AT);
            let value = twice[name].clone();
            twice.append(name, value);
            unauthorised(&rig, &twice, body);
        }
        for bad in [
            "",
            &right[..126],
            &format!("{right}00"),
            &format!("zz{}", &right[2..]),
            &format!("+f{}", &right[2..]),
        ] {
            unauthorised(&rig, &headers(bad, SIGNED_AT), body);
        }
        for bad in ["", "1798507200 1"] {
            unauthorised(&rig, &headers(&sign(bad, body), bad), body);
        }
    }
}

/// The message is the timestamp and then the body, written out here so that a helper cannot mirror a fault.
#[test]
fn the_signed_message_is_timestamp_then_body() {
    let rig = Rig::new();
    let message = br#"1798507200{"type":1}"#;
    let signature = common::hex(&signing_key().sign(message).to_bytes());
    let answer = rig.send(&headers(&signature, "1798507200"), br#"{"type":1}"#);
    assert_eq!(answer.status, StatusCode::OK);
    // The same bytes, split elsewhere: they verify, and the whole body is parsed.
    for (timestamp, body) in [
        ("179850720", &br#"0{"type":1}"#[..]),
        ("1798507200{", br#""type":1}"#),
    ] {
        let answer = rig.send(&headers(&signature, timestamp), body);
        assert_eq!(answer.status, StatusCode::BAD_REQUEST);
    }
}

/// RFC 8032, section 7.1, test 2: the message is the one byte `r`.
#[test]
fn a_published_vector() {
    let key = "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c";
    let bytes: Vec<u8> = (0..32)
        .map(|at| u8::from_str_radix(&key[at * 2..at * 2 + 2], 16).unwrap())
        .collect();
    let mut rig = Rig::new();
    rig.discord.public_key = VerifyingKey::from_bytes(&bytes.try_into().unwrap()).unwrap();
    let signature = "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da\
                     085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00";
    let answer = rig.send(&headers(signature, "r"), b"");
    assert_eq!(answer.status, StatusCode::BAD_REQUEST);
    unauthorised(&rig, &headers(signature, "s"), b"");
}

#[test]
fn a_ping() {
    let answer = Rig::new().signed(br#"{"type":1,"token":"x","user":5}"#);
    assert_eq!(answer.status, StatusCode::OK);
    assert_eq!(answer.body.as_deref(), Some(r#"{"type":1}"#));
    assert_eq!(answer.line, None);
}

#[track_caller]
fn holds_only(text: &str, own: &str, other: &str) {
    for marker in markers(own) {
        assert!(text.contains(&marker), "{marker} is not in {text}");
    }
    for marker in markers(other) {
        assert!(!text.contains(&marker), "{marker} is in {text}");
    }
}

#[test]
fn each_player_sees_their_own_game_only() {
    let users = [(OWNER_ID, "owner", "Owner"), (ALICE_ID, "alice", "Alice")];
    let mut rig = Rig::new();
    for (_, name, who) in users {
        let connection = rig.connect(name);
        rig.snapshot(connection, marked_snapshot(who));
    }
    for in_server in [true, false] {
        holds_only(&rig.whole(&command(OWNER_ID, in_server)), "Owner", "Alice");
        holds_only(&rig.whole(&command(ALICE_ID, in_server)), "Alice", "Owner");
    }

    // Only the other's game runs.
    for (at, (_, name, who)) in users.into_iter().enumerate() {
        let (asker, ..) = users[1 - at];
        let mut rig = Rig::new();
        let connection = rig.connect(name);
        rig.snapshot(connection, marked_snapshot(who));
        for in_server in [true, false] {
            assert_eq!(
                rig.ask(&command(asker, in_server)),
                "Nothing has come from the game since the bridge started."
            );
        }
    }
}

#[test]
fn a_user_who_is_no_player_learns_nothing() {
    let mut bodies = Vec::new();
    for running in [None, Some(("owner", "Owner")), Some(("alice", "Alice"))] {
        let mut rig = Rig::new();
        if let Some((name, who)) = running {
            let connection = rig.connect(name);
            rig.snapshot(connection, marked_snapshot(who));
        }
        for in_server in [true, false] {
            let body = command(UNKNOWN_ID, in_server).to_string();
            let answer = rig.signed(body.as_bytes());
            assert_eq!(answer.line, Some(UNKNOWN_USER));
            let body = answer.body.unwrap();
            assert_eq!(answer_text(&body), NOT_SET_UP);
            bodies.push(body);
        }
    }
    assert!(bodies.iter().all(|body| *body == bodies[0]));
}

#[test]
fn nothing_but_the_user_chooses_the_player() {
    let mut rig = Rig::new();
    for (name, who) in [("owner", "Owner"), ("alice", "Alice")] {
        let connection = rig.connect(name);
        rig.snapshot(connection, marked_snapshot(who));
    }
    let mut body = command(OWNER_ID, true);
    body["data"] = json!({
        "name": "alice",
        "options": [{ "name": "player", "value": ALICE_ID }],
        "resolved": { "users": { ALICE_ID: { "id": ALICE_ID } } },
    });
    body["target"] = json!({ "id": ALICE_ID });
    holds_only(&rig.whole(&body), "Owner", "Alice");

    // `member` counts, also when `user` names another.
    let mut body = command(ALICE_ID, true);
    body["user"] = json!({ "id": OWNER_ID });
    holds_only(&rig.whole(&body), "Alice", "Owner");
    body["member"]["user"]["id"] = json!(UNKNOWN_ID);
    assert_eq!(rig.ask(&body), NOT_SET_UP);
    // A null `member` is none.
    body["member"] = Value::Null;
    holds_only(&rig.whole(&body), "Owner", "Alice");

    let body = command(OWNER_ID, false).to_string();
    assert_eq!(rig.signed(body.as_bytes()).line, Some(ANSWERED));
}

#[test]
fn what_is_no_command_is_400() {
    let rig = Rig::new();
    let owner = json!({ "id": OWNER_ID });
    for body in [
        "",
        "{ nonsense",
        "null",
        "{}",
        r#"{"type":"2"}"#,
        r#"{"type":2}"#,
        r#"{"type":1}{"type":1}"#,
    ] {
        let answer = rig.signed(body.as_bytes());
        assert_eq!(answer.status, StatusCode::BAD_REQUEST, "{body}");
        assert_eq!((answer.body, answer.line), (None, None));
    }
    let mut third = command(OWNER_ID, true);
    third["type"] = json!(3);
    let bodies = [
        third,
        json!({ "type": 2, "member": {}, "user": owner }),
        json!({ "type": 2, "user": {} }),
        json!({ "type": 2, "user": { "id": 111 } }),
        json!({ "type": 2, "user": { "id": "" } }),
        json!({ "type": 2, "user": { "id": format!("+{OWNER_ID}") } }),
        json!({ "type": 2, "user": { "id": format!("0{OWNER_ID}") } }),
    ];
    for body in bodies {
        let answer = rig.signed(body.to_string().as_bytes());
        assert_eq!(answer.status, StatusCode::BAD_REQUEST, "{body}");
    }
}

#[test]
fn the_same_snapshot_after_a_reconnect_is_not_new() {
    let mut rig = Rig::new();
    let owner = command(OWNER_ID, false);
    for name in ["owner", "alice"] {
        let first = rig.connect(name);
        rig.snapshot(first, marked_snapshot("Owner"));
    }
    let alice = command(ALICE_ID, false);
    rig.now += Duration::from_secs(600);
    for (name, asked) in [("owner", &owner), ("alice", &alice)] {
        let second = rig.connect(name);
        rig.snapshot(second, marked_snapshot("Owner"));
        let text = rig.ask(asked);
        assert!(text.starts_with("No news from the game for 10 minutes."));
        assert!(text.ends_with("Updated 10 minutes ago."));
        rig.players.ended(second, rig.now);
        rig.snapshot(second, Value::Null);
        assert!(rig.ask(asked).starts_with("No news"));
    }
}

/// Every age here is 3 seconds, so only the connection decides what is said of the news.
#[test]
fn whether_the_mod_is_connected_is_said() {
    for (name, user) in [("owner", OWNER_ID), ("alice", ALICE_ID)] {
        let asked = command(user, false);
        let mut rig = Rig::new();
        let connection = rig.connect(name);
        rig.snapshot(connection, marked_snapshot("Owner"));
        rig.now += Duration::from_secs(3);
        let text = rig.ask(&asked);
        assert!(!text.contains("No news"), "{name}: {text}");
        rig.players.ended(connection, rig.now);
        let text = rig.ask(&asked);
        assert!(
            text.starts_with("No news from the game for 3 seconds."),
            "{name}: {text}"
        );

        let connection = rig.connect(name);
        rig.snapshot(connection, Value::Null);
        assert_eq!(
            rig.ask(&asked),
            "The game is running, but no character is open.",
            "{name}"
        );
        rig.players.ended(connection, rig.now);
        assert_eq!(rig.ask(&asked), "The game is not connected.", "{name}");
    }
}
