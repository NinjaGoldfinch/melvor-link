//! What another player's snapshot takes to keep. One test alone: the allocator counts for the whole program.

mod common;

use common::MOD_TOKEN;
use melvor_bridge::players::{Players, Roster};
use melvor_bridge::settings::PlayerToken;
use melvor_bridge::{Message, Token};
use serde_json::Value;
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
}
