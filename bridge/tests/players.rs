//! The plain code of [`melvor_bridge::players`].

mod common;

use common::{ALICE_TOKEN, BOB_TOKEN, MOD_TOKEN, alert, snapshot};
use melvor_bridge::Token;
use melvor_bridge::event::HubEvent;
use melvor_bridge::players::{Connection, PlayerId, Players, Roster};
use melvor_bridge::settings::PlayerToken;
use melvor_bridge::state::Alert;
use serde_json::{Value, json};
use std::time::Duration;

fn at(seconds: u64) -> Duration {
    Duration::from_secs(seconds)
}

fn roster() -> Roster {
    let others = [("alice", ALICE_TOKEN), ("bob", BOB_TOKEN)].map(|(name, token)| PlayerToken {
        name: name.to_owned(),
        token: Token::new(token),
    });
    Roster::new(Token::new(MOD_TOKEN), others.into())
}

/// The players, the owner's id and alice's.
fn players() -> (Players, PlayerId, PlayerId) {
    let roster = roster();
    let players = Players::new(&roster, at(300), at(1_798_507_200));
    let id = |name| roster.by_name(name).unwrap();
    (players, id("owner"), id("alice"))
}

fn snap(players: &mut Players, connection: Connection, now: u64, data: Value) -> Vec<HubEvent> {
    players.on_snapshot(connection, at(now), data).unwrap()
}

fn taken_at(players: &Players, player: PlayerId) -> Value {
    players.snapshot(player).unwrap().data["taken_at"].clone()
}

#[test]
fn a_token_tells_who_it_is() {
    let roster = roster();
    let name = |token: &str| {
        let found = roster.find(&Token::new(token));
        found.map(|id| roster.name(id).to_owned())
    };
    assert_eq!(name(MOD_TOKEN).as_deref(), Some("owner"));
    assert_eq!(name(ALICE_TOKEN).as_deref(), Some("alice"));
    assert_eq!(name(BOB_TOKEN).as_deref(), Some("bob"));
    let longer = format!("{MOD_TOKEN}0");
    let same_length = "x".repeat(MOD_TOKEN.len());
    for nobody in ["", "short", &longer, &same_length] {
        assert_eq!(name(nobody), None);
    }
}

#[test]
fn only_the_owners_alerts_reach_the_hub() {
    let (mut players, owner, alice) = players();
    let mine = players.hello(owner, at(0));
    let open = alert("a:food:1", "food", "open");
    assert!(matches!(
        players.alert(mine, at(0), &open),
        Alert::PassOn(_)
    ));

    let theirs = players.hello(alice, at(1));
    let mut death = alert("b:death:1", "x", "open");
    death["state"] = Value::Null;
    death["dedupe_key"] = Value::Null;
    for data in [
        death,
        alert("b:food:2", "food", "open"),
        alert("b:food:3", "food", "resolved"),
        open.clone(),
        json!("nonsense"),
    ] {
        assert!(matches!(
            players.alert(theirs, at(1), &data),
            Alert::Nowhere
        ));
    }
    assert!(snap(&mut players, theirs, 2, snapshot("t1")).is_empty());
    assert!(snap(&mut players, theirs, 3, Value::Null).is_empty());
    assert!(snap(&mut players, theirs, 4, snapshot("t2")).is_empty());
    for now in [40, 400, 4000] {
        assert!(players.tick(at(now)).is_empty());
    }
    players.ended(theirs, at(4001));
    assert!(players.tick(at(9000)).is_empty());

    // The owner's is still open, and the owner's own absence resolves it, once.
    assert!(matches!(
        players.alert(mine, at(9000), &open),
        Alert::Repeated
    ));
    let again = players.hello(alice, at(9000));
    players.ended(mine, at(9001));
    let events = players.tick(at(9301));
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].title, "\u{1f4a4} The game is gone");
    assert!(snap(&mut players, again, 9302, snapshot("t3")).is_empty());
    assert!(players.tick(at(9600)).is_empty());
}

#[test]
fn the_owner_resolves_their_own_alert_while_another_is_connected() {
    let (mut players, owner, alice) = players();
    let mine = players.hello(owner, at(0));
    players.alert(mine, at(0), &alert("a:food:1", "food", "open"));
    let theirs = players.hello(alice, at(1));
    players.alert(theirs, at(1), &alert("a:food:1", "food", "resolved"));
    players.ended(theirs, at(2));
    let resolved = alert("a:food:2", "food", "resolved");
    assert!(matches!(
        players.alert(mine, at(2), &resolved),
        Alert::PassOn(_)
    ));
    players.ended(mine, at(3));
    assert!(players.tick(at(400)).is_empty());
}

#[test]
fn a_hello_replaces_only_the_same_players_connection() {
    let (mut players, owner, alice) = players();
    let mine = players.hello(owner, at(0));
    let theirs = players.hello(alice, at(0));
    assert_eq!((mine.number(), theirs.number()), (1, 1));
    snap(&mut players, mine, 1, snapshot("owner-1"));
    snap(&mut players, theirs, 1, snapshot("alice-1"));

    let newer = players.hello(alice, at(2));
    snap(&mut players, mine, 3, snapshot("owner-2"));
    assert_eq!(taken_at(&players, owner), "owner-2");
    assert_eq!(taken_at(&players, alice), "alice-1");

    players.hello(owner, at(4));
    snap(&mut players, newer, 5, snapshot("alice-2"));
    assert_eq!(taken_at(&players, owner), "owner-2");
    assert_eq!(taken_at(&players, alice), "alice-2");
}

#[test]
fn a_replaced_connections_snapshot_changes_nothing() {
    let (mut players, owner, alice) = players();
    for player in [owner, alice] {
        let old = players.hello(player, at(0));
        snap(&mut players, old, 1, snapshot("t1"));
        players.hello(player, at(2));
        for data in [json!({ "nonsense": 1 }), snapshot("t2"), Value::Null] {
            assert!(snap(&mut players, old, 3, data).is_empty());
        }
        let kept = players.snapshot(player).unwrap();
        assert_eq!(kept.data, snapshot("t1"));
        assert_eq!((kept.arrived, kept.fresh_at), (at(1), Some(at(1))));
    }
}

#[test]
fn each_players_fresh_time() {
    let (mut players, owner, alice) = players();
    for player in [owner, alice] {
        assert!(players.snapshot(player).is_none());
        let connection = players.hello(player, at(0));
        snap(&mut players, connection, 1, snapshot("t1"));
        snap(&mut players, connection, 5, snapshot("t1"));
        let kept = players.snapshot(player).unwrap();
        assert_eq!((kept.arrived, kept.fresh_at), (at(5), Some(at(1))));
        let nonsense = json!({ "nonsense": 1 });
        assert!(players.on_snapshot(connection, at(6), nonsense).is_none());
        snap(&mut players, connection, 7, Value::Null);
        let kept = players.snapshot(player).unwrap();
        assert_eq!((kept.data, kept.fresh_at), (Value::Null, None));
    }
}

#[test]
fn what_was_last_done_is_kept() {
    let (mut players, owner, alice) = players();
    let kept = |players: &Players, player| {
        let last = players.snapshot(player).unwrap().last.unwrap();
        (
            last.seen_at,
            last.character.unwrap(),
            last.activity.unwrap(),
        )
    };
    let data = |taken_at: &str, target: &str| {
        let mut data = snapshot(taken_at);
        data["action"] = json!({ "target": target });
        data
    };
    for player in [owner, alice] {
        let old = players.hello(player, at(0));
        snap(&mut players, old, 1, data("t1", "Wolf"));
        let first = (at(1), "ExampleCharacter".to_owned(), "Wolf".to_owned());
        assert_eq!(kept(&players, player), first);
        // Sent again, then null, then without a `taken_at`.
        snap(&mut players, old, 5, data("t1", "Wolf"));
        assert_eq!(kept(&players, player), first);
        snap(&mut players, old, 6, Value::Null);
        assert_eq!(kept(&players, player), first);
        let nonsense = json!({ "character": "Other", "action": null });
        assert!(players.on_snapshot(old, at(7), nonsense).is_none());
        assert_eq!(kept(&players, player), first);

        players.hello(player, at(8));
        snap(&mut players, old, 9, data("t2", "Bear"));
        assert_eq!(kept(&players, player), first);
    }
}

#[test]
fn only_the_owners_open_alerts_are_renewed() {
    let (mut players, owner, alice) = players();
    let mine = players.hello(owner, at(0));
    let theirs = players.hello(alice, at(0));
    players.alert(mine, at(0), &alert("a:food:1", "food", "open"));
    players.alert(theirs, at(0), &alert("b:bank:1", "bank", "open"));

    let mut renewed = Vec::new();
    for now in 1..=3 * 3600 {
        assert!(players.tick(at(now)).is_empty());
        renewed.extend(players.renewal(at(now)));
    }
    assert_eq!(renewed.len(), 9);
    let food = Some("melvor-idle-2:ExampleCharacter:food");
    assert!(renewed.iter().all(|e| e.dedupe_key.as_deref() == food));
}
