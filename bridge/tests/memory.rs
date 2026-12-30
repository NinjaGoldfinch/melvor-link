//! What the other players' snapshots and the owner's open alerts take to keep. One test alone: the allocator
//! counts for the whole program.

mod common;

use common::MOD_TOKEN;
use melvor_bridge::players::{Players, Roster};
use melvor_bridge::settings::PlayerToken;
use melvor_bridge::state::{Alert, MAX_OPEN, State};
use melvor_bridge::{Message, Token};
use serde_json::{Value, json};
use std::alloc::{GlobalAlloc, Layout, System};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

static HELD: AtomicUsize = AtomicUsize::new(0);

struct Counting;

// SAFETY: every call goes to `System` unchanged. The provided `realloc` uses `alloc` and `dealloc`.
unsafe impl GlobalAlloc for Counting {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        HELD.fetch_add(layout.size(), Ordering::Relaxed);
        // SAFETY: the caller's promise is passed on.
        unsafe { System.alloc(layout) }
    }

    unsafe fn dealloc(&self, pointer: *mut u8, layout: Layout) {
        HELD.fetch_sub(layout.size(), Ordering::Relaxed);
        // SAFETY: the caller's promise is passed on.
        unsafe { System.dealloc(pointer, layout) }
    }
}

#[global_allocator]
static ALLOCATOR: Counting = Counting;

/// A snapshot message of just under 64 KB, with a list of `item`.
fn message(item: &str) -> String {
    let count = 64_000 / (item.len() + 1);
    let list = vec![item; count].join(",");
    let text = format!(
        r#"{{"v":1,"type":"snapshot","id":"m-1","session":"a","sent_at":"t","data":{{"taken_at":"{}","x":[{list}]}}}}"#,
        item.len()
    );
    assert!((60_000..=64 * 1024).contains(&text.len()), "{}", text.len());
    text
}

fn data(text: &str) -> Value {
    match serde_json::from_str(text).unwrap() {
        Message::Snapshot { data, .. } => data,
        other => panic!("{other:?}"),
    }
}

/// An open alert whose event is just under 4 KB of JSON, with 25 fields as small as they come.
fn large_alert(number: usize) -> Value {
    let mut data = common::alert(&format!("a:x:{number}"), &format!("n{number}"), "open");
    data["fields"] = json!({});
    for field in 'a'..='y' {
        data["fields"][field.to_string()] = json!(1);
    }
    // The hub gets `expires_in_seconds` too, which takes 26 bytes.
    let room = 4090 - 26 - data.to_string().len() + data["title"].as_str().unwrap().len();
    data["title"] = json!("a".repeat(room));
    data
}

fn the_open_alerts_take_little_room() {
    let before = HELD.load(Ordering::Relaxed);
    let mut state = State::new(Duration::from_secs(300), Duration::ZERO);
    let connection = state.hello(Duration::ZERO);
    for number in 0..MAX_OPEN {
        let taken = state.alert(connection, Duration::ZERO, &large_alert(number));
        let Alert::PassOn(event) = taken else {
            panic!("not passed on: {taken:?}");
        };
        let length = serde_json::to_vec(&event).unwrap().len();
        assert!((4080..=4096).contains(&length), "{length}");
    }
    let held = HELD.load(Ordering::Relaxed).saturating_sub(before);
    assert!(held < 4 * 1024 * 1024, "{held} bytes are held");
    // All of them are there.
    state.ended(connection, Duration::ZERO);
    assert_eq!(state.tick(Duration::from_secs(300)).len(), MAX_OPEN);
}

#[test]
fn the_other_players_snapshots_take_little_room() {
    let others = (0..15).map(|number| PlayerToken {
        name: format!("p{number}"),
        token: Token::new(format!("made-up-player-token-{number:020}")),
    });
    let roster = Roster::new(Token::new(MOD_TOKEN), others.collect());
    let nested = format!("{}0{}", r#"{"":"#.repeat(100), "}".repeat(100));

    for item in [nested.as_str(), "1e15"] {
        let text = message(item);
        let before = HELD.load(Ordering::Relaxed);
        let mut players = Players::new(&roster, Duration::from_secs(300), Duration::ZERO);
        for player in roster.ids().skip(1) {
            let connection = players.hello(player, Duration::ZERO);
            let kept = players.on_snapshot(connection, Duration::ZERO, data(&text));
            assert!(kept.is_some());
        }
        let held = HELD.load(Ordering::Relaxed).saturating_sub(before);
        assert!(held < 8 * 1024 * 1024, "{held} bytes are held");

        let sent = data(&text);
        for player in roster.ids().skip(1) {
            assert_eq!(players.snapshot(player).unwrap().data, sent);
        }
    }

    the_open_alerts_take_little_room();
}
