//! Made-up values and fakes the tests share.
#![allow(dead_code)]

use melvor_bot::Id;
use melvor_bot::bridge::{CardAnswer, Source};
use melvor_bot::card::Card;
use melvor_bot::discord::Discord;
use melvor_bot::http::Body;
use melvor_bot::keeper::{Answer, Request};
use melvor_bot::log::Log;
use serde_json::{Value, json};
use std::collections::VecDeque;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::time::{Instant, sleep};

pub const BOT_TOKEN: &str = "made-up-bot.token-7777777777777777777777";
pub const CARD_TOKEN: &str = "made-up-card-token-6666666666666666666";
pub const CHANNEL: &str = "111111111111111111";
pub const MESSAGE: &str = "2222222222222222222";

pub fn channel() -> Id {
    Id::parse(CHANNEL).unwrap()
}

pub fn message() -> Id {
    Id::parse(MESSAGE).unwrap()
}

pub fn card_json(title: &str, color: u32, time: &str) -> Value {
    json!({
        "author": { "name": "ExampleCharacter" },
        "title": title,
        "color": color,
        "footer": { "text": "Last updated" },
        "timestamp": time,
    })
}

pub fn card(title: &str, color: u32, time: &str) -> Card {
    Card::parse(card_json(title, color, time).to_string().as_bytes()).unwrap()
}

pub fn answer(status: u16, body: &str) -> Answer {
    Answer::Status {
        status,
        retry_after: None,
        body: Body::Whole(body.as_bytes().to_vec()),
    }
}

pub fn limited(retry_after: Option<&str>) -> Answer {
    Answer::Status {
        status: 429,
        retry_after: retry_after.map(str::to_owned),
        body: Body::Whole(Vec::new()),
    }
}

pub fn taken(id: &str) -> Answer {
    answer(200, &json!({ "id": id }).to_string())
}

/// A folder of its own, removed when dropped.
pub struct Folder(pub PathBuf);

impl Folder {
    pub fn new() -> Folder {
        static NEXT: AtomicU32 = AtomicU32::new(0);
        let number = NEXT.fetch_add(1, Ordering::Relaxed);
        let path = PathBuf::from(env!("CARGO_TARGET_TMPDIR"))
            .join(format!("bot-{}-{number}", std::process::id()));
        let _ = std::fs::remove_dir_all(&path);
        std::fs::create_dir_all(&path).unwrap();
        Folder(path)
    }
}

impl Drop for Folder {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

#[derive(Clone, Default)]
pub struct Lines(Arc<Mutex<Vec<String>>>);

impl Lines {
    pub fn log(&self) -> Log {
        let lines = self.0.clone();
        Log::to(move |line| lines.lock().unwrap().push(line.to_owned()))
    }

    pub fn all(&self) -> Vec<String> {
        self.0.lock().unwrap().clone()
    }

    pub fn count(&self, part: &str) -> usize {
        self.all().iter().filter(|line| line.contains(part)).count()
    }
}

/// What the fake Discord does with its next request.
pub enum Step {
    Answer(Answer),
    /// Takes the request, and the answer is lost.
    Lose,
    /// Takes the request after this long.
    Slow(Duration),
    Hang,
}

#[derive(Default)]
pub struct Server {
    pub requests: Vec<(Instant, Request)>,
    /// Each message's id, nonce and card.
    pub messages: Vec<(Id, String, Value)>,
    pub script: VecDeque<Step>,
    /// Given when the script has ended. None for a Discord that works.
    pub always: Option<Answer>,
}

impl Server {
    fn take(&mut self, request: &Request) -> Answer {
        match request {
            Request::Make { card, nonce } => {
                let id = match self.messages.iter().find(|(_, n, _)| n == nonce) {
                    Some((id, ..)) => *id,
                    None => {
                        let number = 2000 + self.messages.len();
                        let id = Id::parse(&number.to_string()).unwrap();
                        self.messages.push((id, nonce.clone(), card.embed()));
                        id
                    }
                };
                taken(&id.to_string())
            }
            Request::Edit { message, card } => {
                match self.messages.iter_mut().find(|(id, ..)| id == message) {
                    Some(found) => {
                        found.2 = card.embed();
                        taken(&message.to_string())
                    }
                    None => answer(404, r#"{"code":10008}"#),
                }
            }
        }
    }
}

#[derive(Clone, Default)]
pub struct FakeDiscord(pub Arc<Mutex<Server>>);

impl FakeDiscord {
    pub fn then(&self, step: Step) {
        self.0.lock().unwrap().script.push_back(step);
    }

    pub fn requests(&self) -> Vec<Request> {
        let server = self.0.lock().unwrap();
        server.requests.iter().map(|(_, r)| r.clone()).collect()
    }

    pub fn messages(&self) -> Vec<(Id, String, Value)> {
        self.0.lock().unwrap().messages.clone()
    }
}

impl Discord for FakeDiscord {
    async fn send(&self, request: &Request) -> Answer {
        let step = {
            let mut server = self.0.lock().unwrap();
            server.requests.push((Instant::now(), request.clone()));
            server.script.pop_front()
        };
        match step {
            Some(Step::Answer(answer)) => answer,
            Some(Step::Lose) => {
                self.0.lock().unwrap().take(request);
                Answer::Lost
            }
            Some(Step::Slow(time)) => {
                sleep(time).await;
                self.0.lock().unwrap().take(request)
            }
            Some(Step::Hang) => std::future::pending().await,
            None => {
                let mut server = self.0.lock().unwrap();
                match server.always.clone() {
                    Some(answer) => answer,
                    None => server.take(request),
                }
            }
        }
    }
}

/// The bridge. It gives what was last set.
#[derive(Clone)]
pub struct FakeSource(Arc<Mutex<Value>>, Arc<Mutex<u16>>, Arc<AtomicU32>);

impl FakeSource {
    pub fn new(card: Value) -> FakeSource {
        FakeSource(
            Arc::new(Mutex::new(card)),
            Arc::new(Mutex::new(200)),
            Arc::default(),
        )
    }

    /// How often it was asked.
    pub fn asked(&self) -> u32 {
        self.2.load(Ordering::Relaxed)
    }

    pub fn set(&self, card: Value) {
        *self.0.lock().unwrap() = card;
        self.status(200);
    }

    /// 0 for no answer.
    pub fn status(&self, status: u16) {
        *self.1.lock().unwrap() = status;
    }
}

impl Source for FakeSource {
    async fn card(&self) -> CardAnswer {
        self.2.fetch_add(1, Ordering::Relaxed);
        match *self.1.lock().unwrap() {
            0 => CardAnswer::NoAnswer,
            200 => Card::parse(self.0.lock().unwrap().to_string().as_bytes())
                .map_or(CardAnswer::NotACard, CardAnswer::Card),
            204 => CardAnswer::Nothing,
            other => CardAnswer::Status(other),
        }
    }
}
