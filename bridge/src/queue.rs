//! What waits for the hub, and what to do with each of its answers. No I/O: the loop in [`crate::hub`] sends.

use crate::event::{HubEvent, loggable_kind};
use crate::log::LogLimit;
use std::collections::VecDeque;
use std::time::Duration;

pub const MAX_WAITING: usize = 256;
const FIRST_PAUSE: Duration = Duration::from_secs(2);
const MAX_PAUSE: Duration = Duration::from_secs(60);

/// How one attempt ended.
#[derive(Debug, Clone, Copy)]
pub enum Answer {
    Status {
        status: u16,
        /// `Retry-After`, in seconds.
        retry_after: Option<u64>,
    },
    /// No connection, a broken answer or none in time.
    None,
}

/// What follows from an answer.
#[derive(Debug)]
pub struct Outcome {
    /// None: the event is finished with. Otherwise the pause before it is tried again.
    pub retry_after: Option<Duration>,
    pub line: Option<String>,
}

pub struct Queue {
    waiting: VecDeque<HubEvent>,
    /// The one being sent. Nothing replaces or drops it.
    current: Option<HubEvent>,
    pause: Duration,
    full: bool,
    failing: bool,
    limit: LogLimit,
}

impl Default for Queue {
    fn default() -> Self {
        Queue {
            waiting: VecDeque::new(),
            current: None,
            pause: FIRST_PAUSE,
            full: false,
            failing: false,
            limit: LogLimit::new(Duration::from_secs(600)),
        }
    }
}

impl Queue {
    /// The result is a log line when the queue has just started to drop its oldest.
    pub fn push(&mut self, event: HubEvent) -> Option<&'static str> {
        if let Some(key) = &event.dedupe_key {
            self.waiting.retain(|w| w.dedupe_key.as_ref() != Some(key));
        }
        self.waiting.push_back(event);
        if self.waiting.len() <= MAX_WAITING {
            return None;
        }
        self.waiting.pop_front();
        let first = !self.full;
        self.full = true;
        first.then_some("Too many alerts wait for the hub. The oldest are dropped.")
    }

    /// The event to send now. It stays the same one until [`Queue::answered`] finishes it.
    pub fn next_to_send(&mut self) -> Option<HubEvent> {
        if self.current.is_none() {
            self.current = self.waiting.pop_front();
            if self.waiting.len() < MAX_WAITING {
                self.full = false;
            }
        }
        self.current.clone()
    }

    pub fn is_empty(&self) -> bool {
        self.current.is_none() && self.waiting.is_empty()
    }

    pub fn answered(&mut self, now: Duration, answer: Answer) -> Outcome {
        let status = match answer {
            Answer::Status { status, .. } => Some(status),
            Answer::None => None,
        };
        if status == Some(202) {
            self.finish();
            let worked_again = std::mem::take(&mut self.failing);
            self.limit.clear();
            return Outcome {
                retry_after: None,
                line: worked_again.then(|| "The hub takes alerts again.".to_owned()),
            };
        }
        if let Some(status @ (400 | 413)) = status {
            let kind = self
                .current
                .as_ref()
                .map_or("other", |event| loggable_kind(&event.kind));
            let line = format!("The hub refused an alert (HTTP {status}, {kind}). It is dropped.");
            self.finish();
            return Outcome {
                retry_after: None,
                line: Some(line),
            };
        }

        let normal = self.pause;
        self.pause = (self.pause * 2).min(MAX_PAUSE);
        let pause = match answer {
            Answer::Status {
                status: 429,
                retry_after: Some(seconds),
            } => Duration::from_secs(seconds).clamp(Duration::from_secs(1), MAX_PAUSE),
            Answer::Status {
                status: 401 | 403, ..
            } => MAX_PAUSE,
            _ => normal,
        };
        let seconds = pause.as_secs();
        let (reason, line) = match status {
            Some(status @ (401 | 403)) => (
                status.to_string(),
                format!(
                    "The hub refused the bridge's token or service (HTTP {status}). Next attempt in {seconds} seconds."
                ),
            ),
            Some(status) => (
                status.to_string(),
                format!(
                    "The hub did not take an alert (HTTP {status}). Next attempt in {seconds} seconds."
                ),
            ),
            None => (
                "none".to_owned(),
                format!("The hub did not answer. Next attempt in {seconds} seconds."),
            ),
        };
        self.failing = true;
        Outcome {
            retry_after: Some(pause),
            line: self.limit.allow(&reason, now).then_some(line),
        }
    }

    fn finish(&mut self) {
        self.current = None;
        self.pause = FIRST_PAUSE;
    }
}
