//! Log lines, for the journal. No line holds a token, a received text, an error's text, the character or an
//! item.

use std::collections::HashMap;
use std::io::Write;
use std::sync::Arc;
use std::time::Duration;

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

    pub fn clear(&mut self) {
        self.last.clear();
    }
}
