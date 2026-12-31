//! When a request goes to Discord and what follows from its answer, as plain code that takes the time as a
//! value. There is at most one request under way, and it is always made of the newest card: nothing queues.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use crate::Id;
use crate::card::Card;
use crate::http::Body;
use crate::log::Fault;
use serde_json::Value;
use std::time::Duration;

/// Between two edits, for a new title or colour.
pub const SOON: Duration = Duration::from_secs(5);
/// Between two edits, for any other change.
pub const SLOW: Duration = Duration::from_secs(60);
/// After 401, 403, another 404 or a new message without a usable id.
pub const LONG: Duration = Duration::from_secs(600);
/// Between two new messages.
pub const BETWEEN_MESSAGES: Duration = Duration::from_secs(600);
/// After another 4xx.
const AFTER_DROP: Duration = Duration::from_secs(60);
/// After a 429 that does not say how long.
const UNSAID: u64 = 60;
/// For how long a new message with an unknown outcome is tried on the usual pauses. Discord knows a nonce
/// for a few minutes only, so a later try can make another message.
const NONCE_TRUSTED: Duration = Duration::from_secs(120);
/// How many tries, one every ten minutes, come before one an hour.
const TEN_MINUTE_TRIES: u32 = 6;
const HOUR: Duration = Duration::from_secs(3600);
/// Discord's code for a message it does not have.
const UNKNOWN_MESSAGE: u64 = 10008;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Request {
    /// A new message. The nonce is the same until the message's id is known.
    Make {
        card: Card,
        nonce: String,
    },
    Edit {
        message: Id,
        card: Card,
    },
}

impl Request {
    fn card(&self) -> &Card {
        match self {
            Request::Make { card, .. } | Request::Edit { card, .. } => card,
        }
    }

    fn what(&self) -> &'static str {
        match self {
            Request::Make { .. } => "a new message",
            Request::Edit { .. } => "an edit",
        }
    }
}

/// How one request ended.
#[derive(Debug, Clone)]
pub enum Answer {
    /// The name lookup, the connection or the TLS handshake failed: Discord got nothing.
    NotSent,
    /// Sent, as far as can be told, and no answer that can be read.
    Lost,
    Status {
        status: u16,
        /// The `Retry-After` header.
        retry_after: Option<String>,
        body: Body,
    },
}

#[derive(Debug, PartialEq, Eq)]
pub enum Next {
    /// Nothing before this time, or before another card when there is none.
    Wait {
        until: Option<Duration>,
        fault: Option<Fault>,
    },
    Send(Request),
}

#[derive(Debug, Default, PartialEq, Eq)]
pub struct Outcome {
    pub fault: Option<Fault>,
    /// The id of a new message, to be kept.
    pub keep: Option<Id>,
}

/// What the message shows.
#[derive(Debug, Default)]
enum Shown {
    /// There is no message, or this run has not yet sent it a card.
    #[default]
    Unsent,
    /// A request may or may not have arrived.
    Unknown,
    Card(Card),
}

/// New messages whose outcome is not known.
#[derive(Debug, Default)]
struct Unsure {
    /// When the first of them was sent. None when there is none.
    since: Option<Duration>,
    /// The usual pauses are over.
    rare: bool,
    tries: u32,
    /// No new message before this.
    not_before: Duration,
}

#[derive(Debug, Default)]
pub struct Keeper {
    newest: Option<Card>,
    shown: Shown,
    message: Option<Id>,
    nonce: Option<String>,
    /// A card Discord refused. It is not sent again.
    dropped: Option<Card>,
    /// When Discord last took an edit or a new message. A refused one is paced by its own pause.
    last_edit: Option<Duration>,
    last_made: Option<Duration>,
    not_before: Duration,
    failures: u32,
    sent_at: Duration,
    unsure: Unsure,
    /// The card of a new message with this nonce that Discord may have made, and whether there was more than
    /// one such card.
    maybe_card: Option<Card>,
    mixed: bool,
    /// Answers to a new message with no usable id.
    without_id: u32,
}

impl Keeper {
    /// `message` is the one kept from before.
    pub fn new(message: Option<Id>) -> Keeper {
        Keeper {
            message,
            ..Keeper::default()
        }
    }

    /// The newest card from the bridge.
    pub fn card(&mut self, card: Card) {
        self.newest = Some(card);
    }

    /// The message that is being edited.
    pub fn message(&self) -> Option<Id> {
        self.message
    }

    /// `nonce` is asked for only when a new message needs one.
    pub fn next(&mut self, now: Duration, nonce: impl FnOnce() -> Option<String>) -> Next {
        let Some((due, card)) = self.due() else {
            return Next::Wait {
                until: None,
                fault: None,
            };
        };
        if due > now {
            return Next::Wait {
                until: Some(due),
                fault: None,
            };
        }
        let request = match self.message {
            Some(message) => Request::Edit { message, card },
            None => {
                let Some(nonce) = self.nonce.clone().or_else(nonce) else {
                    // Never a fixed or empty nonce: no new message without one.
                    self.not_before = now.saturating_add(SLOW);
                    return Next::Wait {
                        until: Some(self.not_before),
                        fault: Some(Fault {
                            key: "nonce".to_owned(),
                            line: "No random number, so no new message is sent.".to_owned(),
                        }),
                    };
                };
                self.nonce = Some(nonce.clone());
                Request::Make { card, nonce }
            }
        };
        self.sent_at = now;
        Next::Send(request)
    }

    /// When the newest card goes out. None when nothing is to be sent.
    fn due(&self) -> Option<(Duration, Card)> {
        let card = self.newest.as_ref()?;
        if self.dropped.as_ref() == Some(card) {
            return None;
        }
        let after = |last: Option<Duration>, pause: Duration| {
            last.map_or(Duration::ZERO, |last| last.saturating_add(pause))
        };
        let due = if self.message.is_some() {
            let pause = match &self.shown {
                Shown::Card(shown) if shown == card => return None,
                Shown::Card(shown) if shown.headline() == card.headline() => SLOW,
                _ => SOON,
            };
            after(self.last_edit, pause)
        } else {
            if self.without_id >= 2 {
                return None;
            }
            after(self.last_made, BETWEEN_MESSAGES).max(self.unsure.not_before)
        };
        Some((due.max(self.not_before), card.clone()))
    }

    pub fn answered(&mut self, now: Duration, request: &Request, answer: Answer) -> Outcome {
        let making = matches!(request, Request::Make { .. });
        let (status, retry_after, body) = match answer {
            Answer::NotSent => {
                let line = format!(
                    "Discord could not be reached for {}. Trying again.",
                    request.what()
                );
                self.pause_on_the_series(now);
                return fault(request, "unreached", line);
            }
            Answer::Lost => return self.unknown(now, request, None),
            Answer::Status {
                status,
                retry_after,
                body,
            } => (status, retry_after, body),
        };
        match status {
            200..=299 if making => self.made(now, request, body),
            200..=299 => {
                self.definite();
                self.last_edit = Some(now);
                self.shown = Shown::Card(request.card().clone());
                self.dropped = None;
                Outcome::default()
            }
            400..=499 => self.refused(now, request, status, retry_after, &body),
            _ => self.unknown(now, request, Some(status)),
        }
    }

    /// A definite answer: the pauses of the series start again.
    fn definite(&mut self) {
        self.failures = 0;
    }

    fn pause_on_the_series(&mut self, now: Duration) {
        let pause = match self.failures {
            0 => 5,
            1 => 10,
            2 => 20,
            3 => 40,
            _ => 60,
        };
        self.failures = self.failures.saturating_add(1);
        self.not_before = now.saturating_add(Duration::from_secs(pause));
    }

    /// What Discord did with the request is not known.
    fn unknown(&mut self, now: Duration, request: &Request, status: Option<u16>) -> Outcome {
        self.pause_on_the_series(now);
        match request {
            Request::Edit { .. } => self.shown = Shown::Unknown,
            Request::Make { card, .. } => {
                self.may_be_made(card);
                let unsure = &mut self.unsure;
                let since = *unsure.since.get_or_insert(self.sent_at);
                if unsure.rare {
                    unsure.tries = unsure.tries.saturating_add(1);
                } else if self.not_before > since.saturating_add(NONCE_TRUSTED) {
                    unsure.rare = true;
                }
                if unsure.rare {
                    let pause = if unsure.tries < TEN_MINUTE_TRIES {
                        LONG
                    } else {
                        HOUR
                    };
                    unsure.not_before = self.sent_at.saturating_add(pause);
                }
            }
        }
        let what = request.what();
        match status {
            Some(status) => fault(
                request,
                &status.to_string(),
                format!("Discord answered {status} to {what}. Trying again."),
            ),
            None => fault(
                request,
                "lost",
                format!("Discord gave no answer to {what}. Trying again."),
            ),
        }
    }

    fn may_be_made(&mut self, card: &Card) {
        self.mixed |= self.maybe_card.as_ref().is_some_and(|c| c != card);
        self.maybe_card = Some(card.clone());
    }

    /// Before a new nonce, or once the message is known.
    fn forget_attempts(&mut self) {
        self.unsure = Unsure::default();
        self.maybe_card = None;
        self.mixed = false;
    }

    /// A 2xx to a new message.
    fn made(&mut self, now: Duration, request: &Request, body: Body) -> Outcome {
        let id = match body {
            Body::Broken => return self.unknown(now, request, None),
            Body::TooLarge => None,
            Body::Whole(bytes) => serde_json::from_slice::<Value>(&bytes)
                .ok()
                .and_then(|value| value.get("id")?.as_str().and_then(Id::parse)),
        };
        let Some(id) = id else {
            // The message is probably there. Without a limit this would fill the channel.
            self.without_id = self.without_id.saturating_add(1);
            self.not_before = now.saturating_add(LONG);
            self.may_be_made(request.card());
            return if self.without_id < 2 {
                fault(
                    request,
                    "no id",
                    format!(
                        "Discord gave no usable id for a new message. Next attempt in {} seconds.",
                        LONG.as_secs()
                    ),
                )
            } else {
                fault(
                    request,
                    "no id again",
                    "Discord gave no usable id for a new message again. No further message is made until \
                     a restart."
                        .to_owned(),
                )
            };
        };
        self.definite();
        let card = request.card();
        // A repeated nonce gives back the first message, with the card it was first sent with.
        let other = self.mixed || self.maybe_card.as_ref().is_some_and(|c| c != card);
        self.shown = if other {
            Shown::Unknown
        } else {
            Shown::Card(card.clone())
        };
        self.message = Some(id);
        self.nonce = None;
        self.forget_attempts();
        self.dropped = None;
        self.last_made = Some(now);
        self.last_edit = Some(now);
        Outcome {
            fault: None,
            keep: Some(id),
        }
    }

    /// A 4xx.
    fn refused(
        &mut self,
        now: Duration,
        request: &Request,
        status: u16,
        retry_after: Option<String>,
        body: &Body,
    ) -> Outcome {
        self.definite();
        if matches!(request, Request::Make { .. }) {
            self.unsure = Unsure::default();
        }
        let what = request.what();
        let (pause, line) = match status {
            404 if matches!(request, Request::Edit { .. }) && unknown_message(body) => {
                self.message = None;
                self.nonce = None;
                self.forget_attempts();
                self.shown = Shown::Unsent;
                return fault(
                    request,
                    "gone",
                    "Discord no longer has the message. A new one will be made.".to_owned(),
                );
            }
            401 | 403 | 404 => (
                LONG,
                format!(
                    "Discord answered {status} to {what}. Next attempt in {} seconds.",
                    LONG.as_secs()
                ),
            ),
            429 => (
                Duration::from_secs(wait_of(retry_after.as_deref())),
                format!("Discord answered 429 to {what}. Waiting as long as it asks."),
            ),
            _ => {
                self.dropped = Some(request.card().clone());
                (
                    AFTER_DROP,
                    format!("Discord answered {status} to {what}. That card is dropped."),
                )
            }
        };
        self.not_before = now.saturating_add(pause);
        fault(request, &status.to_string(), line)
    }
}

fn fault(request: &Request, kind: &str, line: String) -> Outcome {
    Outcome {
        fault: Some(Fault {
            key: format!("{} {kind}", request.what()),
            line,
        }),
        keep: None,
    }
}

fn unknown_message(body: &Body) -> bool {
    let Body::Whole(bytes) = body else {
        return false;
    };
    serde_json::from_slice::<Value>(bytes)
        .ok()
        .and_then(|value| value.get("code")?.as_u64())
        == Some(UNKNOWN_MESSAGE)
}

/// The seconds of a `Retry-After`, rounded up, from 1 to 3600. Digits with an optional decimal part and
/// nothing else.
fn wait_of(text: Option<&str>) -> u64 {
    let digits = |text: &str| !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit());
    let Some(text) = text else {
        return UNSAID;
    };
    let (whole, part) = text.split_once('.').unwrap_or((text, "0"));
    if !digits(whole) || !digits(part) {
        return UNSAID;
    }
    // Only too many digits can fail here.
    let seconds = whole.parse::<u64>().unwrap_or(u64::MAX);
    let up = u64::from(part.bytes().any(|b| b != b'0'));
    seconds.saturating_add(up).clamp(1, HOUR.as_secs())
}
