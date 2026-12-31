//! What `/discord` answers, from made-up requests that are signed with a made-up key.

mod common;

use axum::http::{HeaderMap, HeaderValue, StatusCode};
use common::{
    ALICE_ID, ALICE_TOKEN, MOD_TOKEN, OWNER_ID, SIGNED_AT, answer_embed, answer_text, command,
    example, marked_snapshot, markers, sign, signing_key,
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
/// The bridge's start, so that the rig's first snapshot comes at 2026-12-28T17:30:01Z.
const STARTED: Duration = Duration::from_secs(1_798_478_901);
const GREY: u64 = 0x80848E;
const ORANGE: u64 = 0xF0A020;
const GREEN: u64 = 0x3BA55D;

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
        let players = Players::new(&roster, Duration::from_secs(300), STARTED);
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

    /// The embed that answers a command.
    fn embed(&self, command: &Value) -> Value {
        answer_embed(&self.whole(command))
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
            // The whole body, to the letter.
            assert_eq!(
                body,
                r#"{"data":{"allowed_mentions":{"parse":[]},"embeds":[{"description":"You are not set up to use this command."}],"flags":64},"type":4}"#
            );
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
        let embed = rig.embed(asked);
        let text = embed["description"].as_str().unwrap();
        assert!(text.starts_with("No news from the game for 10 minutes."));
        assert_eq!(embed["timestamp"], "2026-12-28T17:30:01.000Z");
        rig.players.ended(second, rig.now);
        rig.snapshot(second, Value::Null);
        assert_eq!(rig.embed(asked)["title"], "\u{1f4a4} The game is closed");
    }
}

/// An answer as it is sent, around one embed.
fn around(embed: Value) -> Value {
    json!({
        "type": 4,
        "data": { "flags": 64, "allowed_mentions": { "parse": [] }, "embeds": [embed] },
    })
}

/// What the owner is answered 3 seconds after the snapshot came.
fn answered(data: Value) -> Value {
    let mut rig = Rig::new();
    let connection = rig.connect("owner");
    rig.snapshot(connection, data);
    rig.now += Duration::from_secs(3);
    serde_json::from_str(&rig.whole(&command(OWNER_ID, true))).unwrap()
}

#[test]
fn the_example_of_hunting_in_full() {
    let data = json!({
        "taken_at": "t1",
        "character": "NinjaGoldfinch",
        "action": {
            "skill_id": "MelvorBase:Hunting",
            "target": "Wild Wolf",
            "skills": [{
                "id": "MelvorBase:Hunting", "name": "Hunting", "level": 81,
                "xp_into_level": 75, "xp_to_next_level": 25, "xp_per_hour": 25455,
                "next_level_at": "2026-12-28T19:30:01Z",
            }],
            "supplies": [{
                "id": "MelvorBase:ReinforcedSnare", "name": "Reinforced Snare", "kind": "item",
                "quantity": 637, "runs_out_at": "2026-12-28T21:30:01Z",
            }],
        },
        "farming": {
            "ready": 0, "growing": 17, "empty": 9, "next_ready_at": "2026-12-28T18:10:00Z",
        },
        "bank": { "used": 221, "max": 2305 },
    });
    let description = "\
**Level 81** \u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b1}\u{25b1}\u{25b1} 75%
Level 82 <t:1798486201:R>. 25,455 XP an hour

\u{1faa4} Reinforced Snare: 637 left, runs out <t:1798493401:R>
\u{1f331} Farm: 17 growing, 9 empty, next ready <t:1798481400:R>
\u{1f392} Bank: 221 of 2,305";
    assert_eq!(
        answered(data),
        around(json!({
            "author": { "name": "NinjaGoldfinch" },
            "title": "\u{1f3f9} Hunting: Wild Wolf",
            "description": description,
            "color": GREEN,
            "footer": { "text": "Last updated" },
            "timestamp": "2026-12-28T17:30:01.000Z",
        }))
    );
}

#[test]
fn the_example_of_a_fight_in_full() {
    let skill = |name: &str, level: u64, percent: u64, rate: u64, at: &str| {
        json!({
            "id": format!("MelvorBase:{name}"), "name": name, "level": level,
            "xp_into_level": percent, "xp_to_next_level": 100 - percent,
            "xp_per_hour": rate, "next_level_at": at,
        })
    };
    let supply = |name: &str, quantity: u64, at: &str| {
        json!({
            "id": format!("MelvorBase:{}", name.replace(' ', "")), "name": name,
            "quantity": quantity, "runs_out_at": at,
        })
    };
    let mut prayer = supply("Prayer Points", 5300, "2026-12-28T20:30:01Z");
    prayer["kind"] = json!("currency");
    let data = json!({
        "taken_at": "t1",
        "character": "NinjaGoldfinch",
        "action": {
            "skill_id": "MelvorBase:Combat",
            "target": "Black Knight",
            "skills": [
                skill("Magic", 72, 41, 18200, "2026-12-28T18:30:01Z"),
                skill("Hitpoints", 70, 66, 6060, "2026-12-28T22:30:01Z"),
            ],
            "supplies": [prayer],
        },
        "combat": {
            "hp": 310, "max_hp": 420,
            "food": supply("Cooked Trout", 212, "2026-12-28T18:30:01Z"),
            "spell": { "runes": [
                supply("Air Rune", 9400, "2026-12-28T19:30:01Z"),
                supply("Fire Rune", 1150, "2026-12-28T17:50:01Z"),
            ] },
        },
        "farming": { "ready": 4, "growing": 13, "empty": 0, "next_ready_at": null },
        "bank": { "used": 221, "max": 2305 },
    });
    let description = "\
\u{2764}\u{fe0f} Health: 310 of 420

**Magic 72** \u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1}\u{25b1} 41%
Level 73 <t:1798482601:R>. 18,200 XP an hour
**Hitpoints 70** \u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b1}\u{25b1}\u{25b1}\u{25b1} 66%
Level 71 <t:1798497001:R>. 6,060 XP an hour

**Runs out first**
\u{26a0}\u{fe0f} Fire Rune: 1,150 left, <t:1798480201:R>
\u{1f356} Cooked Trout: 212 left, <t:1798482601:R>
\u{1f52e} Air Rune: 9,400 left, <t:1798486201:R>
\u{1f64f} Prayer Points: 5,300 left, <t:1798489801:R>

\u{1f331} Farm: **4 ready**, 13 growing
\u{1f392} Bank: 221 of 2,305";
    assert_eq!(
        answered(data),
        around(json!({
            "author": { "name": "NinjaGoldfinch" },
            "title": "\u{2694}\u{fe0f} Fighting: Black Knight",
            "description": description,
            "color": ORANGE,
            "footer": { "text": "Last updated" },
            "timestamp": "2026-12-28T17:30:01.000Z",
        }))
    );
}

/// The contract's example without what a newer mod added.
#[test]
fn an_old_mods_snapshot_in_full() {
    let mut data = example("snapshot.json")["data"].clone();
    let action = data["action"].as_object_mut().unwrap();
    for key in ["supplies", "actions_per_hour", "gold_per_hour"] {
        action.remove(key);
    }
    for pointer in [
        "/combat/food",
        "/combat/ammo",
        "/combat/spell/runes/0",
        "/combat/spell/runes/1",
    ] {
        let supply = data.pointer_mut(pointer).unwrap();
        supply.as_object_mut().unwrap().remove("name");
    }
    let description = "\
\u{2764}\u{fe0f} Health: 310 of 420

**Example Skill 62** \u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b0}\u{25b1}\u{25b1}\u{25b1}\u{25b1} 67%
Level 63 <t:1798479601:R>. 36,000 XP an hour
**Example Mastered Skill 99**
12,000 XP an hour

**Runs out first**
\u{26a0}\u{fe0f} ExampleAirRune: 2,000 left, <t:1798480201:R>
\u{26a0}\u{fe0f} ExampleFood: 18 left, <t:1798480801:R>
\u{1f3f9} ExampleArrows: 640 left, <t:1798481401:R>
\u{1f52e} ExampleMindRune: 1,500 left, <t:1798482601:R>

\u{1f331} Farm: **2 ready**, 4 growing, next ready <t:1798481400:R>
\u{1f392} Bank: 180 of 200";
    assert_eq!(
        answered(data),
        around(json!({
            "author": { "name": "ExampleCharacter" },
            "title": "\u{2694}\u{fe0f} Fighting: Example Enemy",
            "description": description,
            "color": ORANGE,
            "footer": { "text": "Last updated" },
            "timestamp": "2026-12-28T17:30:01.000Z",
        }))
    );
}

/// Every state, for the owner and for another player.
#[test]
fn no_news_and_a_closed_game() {
    for (name, user) in [("owner", OWNER_ID), ("alice", ALICE_ID)] {
        let asked = command(user, false);
        let [hero, foe, ..] = markers("Own");
        let title = |rig: &Rig| rig.embed(&asked)["title"].as_str().unwrap().to_owned();
        let layout = format!("\u{1f3ae} {foe}");

        // Nothing since the start, then a null as the first message.
        let mut rig = Rig::new();
        assert_eq!(
            rig.embed(&asked),
            json!({
                "description": "Nothing has come from the game since the bridge started.",
                "color": GREY,
            })
        );
        let connection = rig.connect(name);
        rig.snapshot(connection, Value::Null);
        assert_eq!(
            rig.embed(&asked),
            json!({ "title": "\u{1f4a4} No character is open", "color": GREEN })
        );
        rig.players.ended(connection, rig.now);
        assert_eq!(
            rig.embed(&asked),
            json!({ "title": "\u{1f4a4} The game is closed", "color": GREY })
        );

        // Connected: 30 and 31 seconds.
        let connection = rig.connect(name);
        rig.snapshot(connection, marked_snapshot("Own"));
        let came = rig.now;
        rig.now = came + Duration::from_secs(30);
        assert!(!rig.ask(&asked).contains("No news"), "{name}");
        rig.now = came + Duration::from_secs(31);
        assert!(
            rig.ask(&asked)
                .starts_with("No news from the game for 31 seconds.")
        );
        assert_eq!(title(&rig), layout);

        // Not connected: 2 minutes and one second more.
        rig.players.ended(connection, rig.now);
        rig.now = came + Duration::from_secs(120);
        assert_eq!(title(&rig), layout);
        assert_eq!(rig.embed(&asked)["color"], GREY);
        rig.now = came + Duration::from_secs(121);
        let kept = json!({
            "author": { "name": hero },
            "title": "\u{1f4a4} The game is closed",
            "description": format!("Last seen <t:1798479001:R>\nLast activity: {foe}"),
            "color": GREY,
            "footer": { "text": "Last updated" },
            "timestamp": "2026-12-28T17:30:01.000Z",
        });
        assert_eq!(rig.embed(&asked), kept, "{name}");

        // A null after a snapshot keeps the last activity.
        let connection = rig.connect(name);
        rig.snapshot(connection, Value::Null);
        let mut open = kept.clone();
        open["title"] = json!("\u{1f4a4} No character is open");
        open["color"] = json!(GREEN);
        assert_eq!(rig.embed(&asked), open, "{name}");
        rig.players.ended(connection, rig.now);
        assert_eq!(rig.embed(&asked), kept, "{name}");
    }
}

#[test]
fn a_last_activity_is_never_shown_to_another() {
    let users = [(OWNER_ID, "owner", "Owner"), (ALICE_ID, "alice", "Alice")];
    let mut rig = Rig::new();
    let connections = users.map(|(_, name, who)| {
        let connection = rig.connect(name);
        rig.snapshot(connection, marked_snapshot(who));
        rig.snapshot(connection, Value::Null);
        connection
    });
    for (title, connected) in [
        ("\u{1f4a4} No character is open", true),
        ("\u{1f4a4} The game is closed", false),
    ] {
        if !connected {
            for connection in connections {
                rig.players.ended(connection, rig.now);
            }
        }
        for ((user, _, who), (.., other)) in users.iter().zip(users.iter().rev()) {
            let embed = rig.embed(&command(user, true));
            let [hero, foe, ..] = markers(who);
            assert_eq!(embed["title"], title);
            assert_eq!(embed["author"]["name"], hero);
            let text = embed["description"].as_str().unwrap();
            assert!(text.ends_with(&format!("\nLast activity: {foe}")), "{text}");
            for marker in markers(other) {
                assert!(!embed.to_string().contains(&marker), "{embed}");
            }
        }
    }
}
