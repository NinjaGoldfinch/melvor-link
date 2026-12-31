//! Log lines, for the journal. No line holds a token, the card, a text of Discord's or an error's own text.

use std::collections::HashMap;
use std::io::Write;
use std::sync::Arc;
use std::time::Duration;

/// How often a line for the same fault may come.
pub const FAULT_EVERY: Duration = Duration::from_secs(600);

#[derive(Clone)]
pub struct Log(Arc<dyn Fn(&str) + Send + Sync>);

impl Log {
    pub fn to(output: impl Fn(&str) + Send + Sync + 'static) -> Self {
        Log(Arc::new(output))
    }

    pub fn stderr() -> Self {
        // A failed write is ignored: there is nowhere else to say so.
        Log::to(|line| {
            let _ = writeln!(std::io::stderr(), "{line}");
        })
    }

    pub fn line(&self, line: &str) {
        (self.0)(line);
    }
}

/// A line about a fault. `key` names the kind of fault, never the line's text.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Fault {
    pub key: String,
    pub line: String,
}

/// Lets a line with one key through once in each period.
pub struct LogLimit {
    every: Duration,
    last: HashMap<String, Duration>,
}

impl LogLimit {
    pub fn new(every: Duration) -> Self {
        LogLimit {
            every,
            last: HashMap::new(),
        }
    }

    pub fn allow(&mut self, key: &str, now: Duration) -> bool {
        if let Some(last) = self.last.get(key)
            && now.saturating_sub(*last) < self.every
        {
            return false;
        }
        self.last.insert(key.to_owned(), now);
        true
    }

    /// Writes the fault's line, unless one of its kind was written lately.
    pub fn fault(&mut self, log: &Log, fault: &Fault, now: Duration) {
        if self.allow(&fault.key, now) {
            log.line(&fault.line);
        }
    }
}
