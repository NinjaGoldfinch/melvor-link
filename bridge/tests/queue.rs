mod common;

use common::alert;
use melvor_bridge::event::HubEvent;
use melvor_bridge::log::LogLimit;
use melvor_bridge::queue::{Answer, Outcome, Queue};
use melvor_bridge::state::{Alert, State};
use std::time::Duration;

fn event(id: &str, key: &str) -> HubEvent {
    HubEvent::from_mod(&alert(id, key, "open")).unwrap()
}

fn status(status: u16) -> Answer {
    Answer::Status {
        status,
        retry_after: None,
    }
}

fn answer(queue: &mut Queue, at: u64, answer: Answer) -> Outcome {
    queue.answered(Duration::from_secs(at), answer)
}

fn pause(outcome: &Outcome) -> u64 {
    outcome.retry_after.expect("finished").as_secs()
}

#[test]
fn in_order_one_at_a_time() {
    let mut queue = Queue::default();
    assert!(queue.next_to_send().is_none());
    queue.push(event("1", "a"));
    queue.push(event("2", "b"));
    assert_eq!(queue.next_to_send().unwrap().id, "1");
    assert_eq!(queue.next_to_send().unwrap().id, "1");
    let done = answer(&mut queue, 0, status(202));
    assert!(done.retry_after.is_none() && done.line.is_none());
    assert_eq!(queue.next_to_send().unwrap().id, "2");
    answer(&mut queue, 0, status(202));
    assert!(queue.is_empty());
}

#[test]
fn a_bad_event_is_dropped_and_said_so() {
    for code in [400, 413] {
        let mut queue = Queue::default();
        queue.push(event("1", "a"));
        queue.next_to_send();
        let outcome = answer(&mut queue, 0, status(code));
        assert!(outcome.retry_after.is_none());
        let line = outcome.line.unwrap();
        assert!(line.contains(&code.to_string()) && line.contains("combat.food_low"));
        assert!(!line.contains("ExampleCharacter"));
        assert!(queue.is_empty());
    }
}

#[test]
fn a_failed_one_is_tried_again_with_growing_pauses() {
    for failure in [
        Answer::None,
        status(500),
        status(503),
        status(200),
        status(307),
        status(404),
    ] {
        let mut queue = Queue::default();
        queue.push(event("1", "a"));
        for expected in [2, 4, 8, 16, 32, 60, 60] {
            assert_eq!(queue.next_to_send().unwrap().id, "1");
            assert_eq!(pause(&answer(&mut queue, 0, failure)), expected);
        }
        let done = answer(&mut queue, 0, status(202));
        assert_eq!(done.line.as_deref(), Some("The hub takes alerts again."));
        queue.push(event("2", "a"));
        queue.next_to_send();
        assert_eq!(pause(&answer(&mut queue, 0, failure)), 2);
    }
}

#[test]
fn too_many_requests_waits_as_asked() {
    let limited = |retry_after| Answer::Status {
        status: 429,
        retry_after,
    };
    for (asked, expected) in [(Some(7), 7), (Some(0), 1), (Some(3600), 60), (None, 2)] {
        let mut queue = Queue::default();
        queue.push(event("1", "a"));
        queue.next_to_send();
        assert_eq!(pause(&answer(&mut queue, 0, limited(asked))), expected);
        assert_eq!(queue.next_to_send().unwrap().id, "1");
    }
}

#[test]
fn a_refused_token_waits_a_minute() {
    for code in [401, 403] {
        let mut queue = Queue::default();
        queue.push(event("1", "a"));
        queue.next_to_send();
        let outcome = answer(&mut queue, 0, status(code));
        assert_eq!(pause(&outcome), 60);
        assert!(outcome.line.unwrap().contains("refused the bridge's token"));
    }
}

#[test]
fn the_same_failure_is_logged_once_in_ten_minutes() {
    let mut queue = Queue::default();
    queue.push(event("1", "a"));
    queue.next_to_send();
    assert!(answer(&mut queue, 0, status(500)).line.is_some());
    assert!(answer(&mut queue, 599, status(500)).line.is_none());
    assert!(answer(&mut queue, 599, Answer::None).line.is_some());
    assert!(answer(&mut queue, 600, status(500)).line.is_some());
    answer(&mut queue, 601, status(202));
    queue.push(event("2", "a"));
    queue.next_to_send();
    assert!(answer(&mut queue, 602, status(500)).line.is_some());
}

#[test]
fn a_newer_one_replaces_a_waiting_one_but_not_the_one_being_sent() {
    let mut queue = Queue::default();
    queue.push(event("1", "a"));
    queue.next_to_send();
    queue.push(event("2", "a"));
    queue.push(event("3", "b"));
    queue.push(event("4", "a"));
    let mut sent = Vec::new();
    while let Some(next) = queue.next_to_send() {
        sent.push(next.id);
        answer(&mut queue, 0, status(202));
    }
    assert_eq!(sent, ["1", "3", "4"]);
}

#[test]
fn at_most_256_wait_and_events_without_a_key_never_replace_each_other() {
    let mut keyless = event("0", "a");
    keyless.dedupe_key = None;
    let mut queue = Queue::default();
    queue.push(keyless.clone());
    queue.next_to_send();
    let mut lines = 0;
    for number in 1..=258 {
        keyless.id = number.to_string();
        lines += usize::from(queue.push(keyless.clone()).is_some());
    }
    assert_eq!(lines, 1);
    // The one being sent stays, and 1 and 2 are gone.
    assert_eq!(queue.next_to_send().unwrap().id, "0");
    answer(&mut queue, 0, status(202));
    assert_eq!(queue.next_to_send().unwrap().id, "3");
    // There is room again, so the next drop is said.
    assert!(queue.push(keyless.clone()).is_none());
    assert!(queue.push(keyless).is_some());
}

#[test]
fn with_the_hub_down_for_50_minutes_one_renewal_of_each_key_waits() {
    let at = Duration::from_secs;
    let mut state = State::new(at(300), at(1_798_507_200));
    let connection = state.hello(at(0));
    let mut queue = Queue::default();
    for name in ["food", "bank"] {
        let data = alert(&format!("a:{name}:1"), name, "open");
        let Alert::PassOn(event) = state.alert(connection, at(0), &data) else {
            panic!("not passed on");
        };
        queue.push(*event);
    }
    let mut newest = Vec::new();
    for now in 1..=50 * 60 {
        // The sender takes one, and the hub does not answer.
        queue.next_to_send();
        answer(&mut queue, now, Answer::None);
        if let Some(event) = state.renewal(at(now)) {
            newest.push(event.id.clone());
            queue.push(event);
        }
    }
    assert_eq!(newest.len(), 4);

    let mut sent = Vec::new();
    while let Some(next) = queue.next_to_send() {
        sent.push(next.id);
        answer(&mut queue, 3000, status(202));
    }
    // The one being sent stays.
    assert_eq!(sent, ["a:food:1", &newest[2], &newest[3]]);
}

#[test]
fn a_log_limit_lets_a_key_through_once_in_its_time() {
    let mut limit = LogLimit::new(Duration::from_secs(60));
    assert!(limit.allow("a", Duration::ZERO));
    assert!(!limit.allow("a", Duration::from_secs(59)));
    assert!(limit.allow("b", Duration::from_secs(59)));
    assert!(limit.allow("a", Duration::from_secs(60)));
}
