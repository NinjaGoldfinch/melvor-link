//! What the bridge gives for a card passes the bot's check, so that the two cannot drift apart.

mod common;

use axum::http::{HeaderMap, Method, header};
use common::CARD_TOKEN;
use melvor_bot::card::Card;
use melvor_bridge::Token;
use melvor_bridge::players::{Players, Roster};
use serde_json::{Value, json};
use std::time::Duration;

fn example() -> Value {
    let path = concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../contract/examples/snapshot.json"
    );
    let text = std::fs::read_to_string(path).unwrap();
    serde_json::from_str::<Value>(&text).unwrap()["data"].take()
}

#[test]
fn the_bridges_cards_pass() {
    for (data, closed) in [(example(), false), (json!(null), false), (example(), true)] {
        let roster = Roster::new(
            Token::new("made-up-mod-token-000000000000000000"),
            Vec::new(),
        );
        let started = Duration::from_secs(1_798_000_000);
        let mut players = Players::new(&roster, Duration::from_secs(300), started);
        let owner = roster.by_name("owner").unwrap();
        let connection = players.hello(owner, Duration::ZERO);
        players
            .on_snapshot(connection, Duration::ZERO, data)
            .unwrap();
        let mut now = Duration::from_secs(1);
        if closed {
            players.ended(connection, now);
            now = Duration::from_secs(600);
        }
        let mut headers = HeaderMap::new();
        let bearer = format!("Bearer {CARD_TOKEN}").parse().unwrap();
        headers.insert(header::AUTHORIZATION, bearer);
        let answer = melvor_bridge::card::answer(
            &Token::new(CARD_TOKEN),
            &Method::GET,
            &headers,
            &roster,
            &players,
            now,
        );
        let body = answer.body.expect("no card");
        let card = Card::parse(body.as_bytes()).expect("refused");
        assert_eq!(card.embed(), serde_json::from_str::<Value>(&body).unwrap());
    }
}
