//! The keeper with made-up time.

mod common;

use common::{answer, card, limited, message, taken};
use melvor_bot::Id;
use melvor_bot::card::Card;
use melvor_bot::http::Body;
use melvor_bot::keeper::{Answer, Keeper, Next, Request};
use std::collections::HashMap;
use std::time::Duration;

const HOUR: u64 = 3600;
const DAY: u64 = 24 * HOUR;
const GREEN: u32 = 0x3B_A55D;
const GREY: u32 = 0x80_848E;

fn a() -> Card {
    card("Wolf", GREEN, "1")
}

struct Sim {
    keeper: Keeper,
    now: u64,
    nonces: u32,
    lines: Vec<String>,
}

impl Sim {
    fn new(message: Option<Id>) -> Sim {
        Sim {
            keeper: Keeper::new(message),
            now: 0,
            nonces: 0,
            lines: Vec::new(),
        }
    }

    /// With a message that shows [`a`], a long time after it was edited.
    fn shown() -> Sim {
        let mut sim = Sim::new(Some(message()));
        sim.keeper.card(a());
        sim.run(1000, |_, _| taken("5"));
        sim
    }

    /// Every request up to, not including, `end`, with its time. A second passes after each answer.
    fn run(
        &mut self,
        end: u64,
        mut discord: impl FnMut(u64, &Request) -> Answer,
    ) -> Vec<(u64, Request)> {
        let mut sent = Vec::new();
        while self.now < end {
            let now = Duration::from_secs(self.now);
            let nonces = &mut self.nonces;
            let next = self.keeper.next(now, || {
                *nonces += 1;
                Some(format!("nonce-{nonces}"))
            });
            match next {
                Next::Wait { until, .. } => {
                    let until = until.map_or(end, |until| until.as_secs());
                    assert!(until > self.now, "no progress");
                    self.now = until.min(end);
                }
                Next::Send(request) => {
                    let answer = discord(self.now, &request);
                    let outcome = self.keeper.answered(now, &request, answer);
                    self.lines.extend(outcome.fault.map(|fault| fault.line));
                    sent.push((self.now, request));
                    self.now += 1;
                }
            }
        }
        sent
    }
}

fn times(sent: &[(u64, Request)]) -> Vec<u64> {
    sent.iter().map(|(at, _)| *at).collect()
}

fn works(_: u64, _: &Request) -> Answer {
    taken("5")
}

fn is_post(request: &Request) -> bool {
    matches!(request, Request::Make { .. })
}

#[test]
fn what_differs_decides_when_an_edit_goes_out() {
    for (next, wait) in [
        (card("Wolf", GREEN, "2"), 60),
        (card("Bear", GREEN, "1"), 5),
        (card("Wolf", GREY, "1"), 5),
    ] {
        let mut sim = Sim::new(None);
        sim.keeper.card(a());
        assert_eq!(times(&sim.run(2, works)), [0]);
        sim.keeper.card(next.clone());
        let sent = sim.run(HOUR, works);
        assert_eq!(times(&sent), [wait]);
        assert_eq!(
            sent[0].1,
            Request::Edit {
                message: Id::parse("5").unwrap(),
                card: next
            }
        );
    }
}

#[test]
fn a_new_colour_two_seconds_after_an_edit_waits_for_the_fifth() {
    let mut sim = Sim::shown();
    sim.keeper.card(card("Bear", GREEN, "1"));
    assert_eq!(times(&sim.run(1002, works)), [1000]);
    sim.keeper.card(card("Bear", GREY, "1"));
    assert_eq!(times(&sim.run(HOUR, works)), [1005]);
}

#[test]
fn ten_changes_within_a_minute() {
    // Every third second. The first goes out at once, the last edit being long ago.
    for (title, expected) in [
        (false, vec![1000, 1060]),
        (true, vec![1000, 1005, 1010, 1015, 1020, 1025, 1030]),
    ] {
        let mut sim = Sim::shown();
        let mut sent = Vec::new();
        for n in 0..10_u64 {
            let text = n.to_string();
            let name = if title { &text } else { "Wolf" };
            sim.keeper.card(card(name, GREEN, &text));
            sent.extend(sim.run(1000 + 3 * (n + 1), works));
        }
        sent.extend(sim.run(HOUR, works));
        assert_eq!(times(&sent), expected);
        let newest = card(if title { "9" } else { "Wolf" }, GREEN, "9");
        let last = Request::Edit {
            message: message(),
            card: newest,
        };
        assert_eq!(sent.last().unwrap().1, last);
    }
}

#[test]
fn an_equal_card_is_never_sent() {
    let mut sim = Sim::shown();
    for n in 0..720 {
        sim.keeper.card(a());
        assert!(sim.run(1000 + 5 * n, works).is_empty());
    }
}

#[test]
fn each_fault_has_its_pauses() {
    let gone = r#"{"code":10008,"message":"Unknown Message"}"#;
    let at_600: Vec<u64> = (0..6).map(|n| 600 * n).collect();
    let every = |pause: u64| {
        (0..HOUR.div_ceil(pause))
            .map(|n| n * pause)
            .collect::<Vec<_>>()
    };
    let series: Vec<u64> = [0, 5, 15, 35]
        .into_iter()
        .chain((0..59).map(|n| 75 + 60 * n))
        .collect();
    let cases: Vec<(&str, Answer, Vec<u64>)> = vec![
        ("401", answer(401, ""), at_600.clone()),
        ("403", answer(403, gone), at_600.clone()),
        ("404", answer(404, r#"{"code":10003}"#), at_600.clone()),
        ("429 of 0", limited(Some("0")), every(1)),
        ("429 of 65", limited(Some("65")), every(65)),
        ("429 of 1336.57", limited(Some("1336.57")), every(1337)),
        (
            "429 of too much",
            limited(Some("999999999999999999999999")),
            vec![0],
        ),
        ("429 of nonsense", limited(Some("soon")), every(60)),
        ("429 with a sign", limited(Some("+5")), every(60)),
        ("429 with an exponent", limited(Some("1e3")), every(60)),
        ("429 of an empty text", limited(Some("")), every(60)),
        ("429 of nothing", limited(None), every(60)),
        ("400", answer(400, ""), vec![0]),
        ("500", answer(500, ""), series.clone()),
        ("302", answer(302, ""), series.clone()),
        ("lost", Answer::Lost, series.clone()),
        ("not sent", Answer::NotSent, series),
    ];
    for (name, given, expected) in cases {
        let mut sim = Sim::shown();
        sim.keeper.card(card("Bear", GREEN, "1"));
        let sent = sim.run(1000 + HOUR, |_, _| given.clone());
        let at: Vec<u64> = times(&sent).iter().map(|at| at - 1000).collect();
        assert_eq!(at, expected, "{name}");
        assert!(sent.iter().all(|(_, request)| !is_post(request)), "{name}");
    }
}

#[test]
fn ten_minutes_of_429_are_far_below_discords_limit() {
    let mut sim = Sim::shown();
    sim.keeper.card(card("Bear", GREEN, "1"));
    assert_eq!(sim.run(1600, |_, _| limited(Some("0"))).len(), 600);
}

#[test]
fn a_dropped_card_is_followed_by_the_next_different_one_after_a_minute() {
    let mut sim = Sim::shown();
    sim.keeper.card(card("Bear", GREEN, "1"));
    sim.run(1001, |_, _| answer(400, ""));
    sim.keeper.card(card("Fox", GREEN, "1"));
    assert_eq!(times(&sim.run(HOUR, works)), [1060]);
}

#[test]
fn an_unknown_message_is_made_anew_at_most_every_ten_minutes() {
    let mut sim = Sim::new(Some(message()));
    sim.keeper.card(a());
    let gone = |_, request: &Request| match request {
        Request::Make { .. } => taken("5"),
        Request::Edit { .. } => answer(404, r#"{"code":10008}"#),
    };
    let sent = sim.run(2, gone);
    assert_eq!(times(&sent), [0, 1]);
    assert!(is_post(&sent[1].1));
    assert_eq!(
        sim.lines,
        ["Discord no longer has the message. A new one will be made."]
    );
    sim.keeper.card(card("Bear", GREEN, "1"));
    let sent = sim.run(700, gone);
    // The edit finds it gone at once, and the next message waits.
    assert_eq!(times(&sent), [6, 601]);
    assert!(is_post(&sent[1].1));
    let Request::Make { nonce, .. } = &sent[1].1 else {
        unreachable!()
    };
    assert_eq!(nonce, "nonce-2");
}

#[test]
fn a_lost_edit_is_followed_by_the_newest_card_even_the_old_one() {
    for lost in [Answer::Lost, answer(502, "")] {
        let mut sim = Sim::shown();
        sim.keeper.card(card("Bear", GREEN, "1"));
        sim.run(1001, |_, _| lost.clone());
        sim.keeper.card(a());
        let sent = sim.run(HOUR, works);
        assert_eq!(times(&sent), [1005]);
    }
}

#[test]
fn a_repeated_post_with_a_new_card_is_followed_by_an_edit() {
    let mut sim = Sim::new(None);
    sim.keeper.card(a());
    let first = sim.run(1, |_, _| Answer::Lost);
    sim.keeper.card(card("Wolf", GREEN, "2"));
    let sent = sim.run(HOUR, works);
    assert_eq!(times(&sent), [5, 10]);
    let nonce = |request: &Request| match request {
        Request::Make { nonce, .. } => nonce.clone(),
        Request::Edit { .. } => String::new(),
    };
    assert_eq!(nonce(&first[0].1), nonce(&sent[0].1));
    assert!(!is_post(&sent[1].1));
}

#[test]
fn two_lost_posts_with_different_cards_are_followed_by_an_edit() {
    let mut sim = Sim::new(None);
    sim.keeper.card(a());
    sim.run(1, |_, _| Answer::Lost);
    sim.keeper.card(card("Bear", GREEN, "1"));
    sim.run(6, |_, _| Answer::Lost);
    // Taken with the second card, which gives back the message with the first.
    let sent = sim.run(HOUR, works);
    assert_eq!(times(&sent), [15, 20]);
    assert!(is_post(&sent[0].1) && !is_post(&sent[1].1));
}

#[test]
fn a_refusal_between_does_not_make_the_first_card_look_shown() {
    let mut sim = Sim::new(None);
    sim.keeper.card(a());
    sim.run(1, |_, _| Answer::Lost);
    sim.keeper.card(card("Bear", GREEN, "1"));
    sim.run(6, |_, _| limited(Some("1")));
    let sent = sim.run(HOUR, works);
    assert_eq!(times(&sent), [6, 11]);
}

#[test]
fn without_a_random_number_no_message_is_made() {
    let mut keeper = Keeper::new(None);
    keeper.card(a());
    for at in [0, 60, 120] {
        let next = keeper.next(Duration::from_secs(at), || None);
        assert!(
            matches!(next, Next::Wait { fault: Some(_), .. }),
            "{next:?}"
        );
    }
}

#[test]
fn after_two_answers_without_a_usable_id_no_message_is_made() {
    let answers = [
        answer(200, r#"{"id":"1/../../x"}"#),
        answer(200, r#"{"id":"1?x=1"}"#),
        answer(200, r#"{"id":5}"#),
        answer(201, "nonsense"),
        Answer::Status {
            status: 200,
            retry_after: None,
            body: Body::TooLarge,
        },
    ];
    for given in answers {
        let mut sim = Sim::new(None);
        sim.keeper.card(a());
        let sent = sim.run(DAY, |_, _| given.clone());
        assert_eq!(times(&sent), [0, 600], "{given:?}");
        assert!(sim.lines[1].contains("until a restart"), "{:?}", sim.lines);
        assert_eq!(sim.keeper.message(), None);
    }
}

#[test]
fn a_fake_that_never_answers_gets_few_messages_in_a_day() {
    let broken = Answer::Status {
        status: 200,
        retry_after: None,
        body: Body::Broken,
    };
    for given in [Answer::Lost, answer(500, ""), broken] {
        let mut sim = Sim::new(None);
        sim.keeper.card(a());
        let mut seen: HashMap<String, u64> = HashMap::new();
        let mut made = 0;
        let sent = sim.run(DAY, |now, request| {
            let Request::Make { nonce, .. } = request else {
                unreachable!()
            };
            // It knows a nonce for three minutes.
            if seen
                .insert(nonce.clone(), now)
                .is_none_or(|last| now - last > 180)
            {
                made += 1;
            }
            given.clone()
        });
        assert!(made <= 30, "{made} messages");
        let at = times(&sent);
        // The series, six that are ten minutes apart, then one an hour.
        assert_eq!(at[..6], [0, 5, 15, 35, 75, 675]);
        assert_eq!(at[10] - at[9], 600);
        assert!(
            at[11..].windows(2).all(|pair| pair[1] - pair[0] == HOUR),
            "{at:?}"
        );
    }
}

#[test]
fn what_was_not_sent_counts_for_nothing() {
    let mut sim = Sim::new(None);
    sim.keeper.card(a());
    sim.run(DAY, |_, _| Answer::NotSent);
    let sent = sim.run(DAY + 61, works);
    assert_eq!(sent.len(), 1, "{sent:?}");
}

#[test]
fn a_discord_that_answers_again_has_its_message_within_an_hour() {
    let mut sim = Sim::new(None);
    sim.keeper.card(a());
    sim.run(2 * HOUR, |_, _| answer(500, ""));
    let sent = sim.run(3 * HOUR, works);
    assert_eq!(sent.len(), 1, "{sent:?}");
    assert!(sim.keeper.message().is_some());
}
