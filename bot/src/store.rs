//! The file that keeps the message's id, so that a restart edits the same message.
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
use serde_json::{Value, json};
use std::fs::{self, File, OpenOptions};
use std::io::{self, ErrorKind, Read, Write};
use std::path::{Path, PathBuf};

pub const FILE: &str = "message.json";
pub const TEMPORARY: &str = "message.json.new";
const PROBE: &str = "probe";
/// A longer file holds no message.
const MAX: usize = 1024;

#[derive(Debug)]
pub struct Store {
    folder: PathBuf,
    channel: Id,
}

impl Store {
    /// The store and the message kept for this channel. A file that is missing, broken or for another channel
    /// holds none. Fails when the folder cannot be written, or something that cannot be read is in the file's
    /// place: the program would otherwise post a new message at every start.
    pub fn open(folder: &Path, channel: Id) -> Result<(Store, Option<Id>), &'static str> {
        const UNREADABLE: &str = "what is kept in STATE_DIRECTORY cannot be read";
        const UNWRITABLE: &str = "STATE_DIRECTORY cannot be written";
        let store = Store {
            folder: folder.to_owned(),
            channel,
        };
        let path = store.folder.join(FILE);
        // Looked at before it is opened: a FIFO would block.
        let message = match fs::symlink_metadata(&path) {
            Ok(found) if found.is_file() => store.load(&path).map_err(|_| UNREADABLE)?,
            Ok(_) => return Err(UNREADABLE),
            Err(error) if error.kind() == ErrorKind::NotFound => None,
            Err(_) => return Err(UNREADABLE),
        };
        store
            .write(PROBE, b"{}")
            .and_then(|()| fs::remove_file(store.folder.join(PROBE)))
            .map_err(|_| UNWRITABLE)?;
        Ok((store, message))
    }

    fn load(&self, path: &Path) -> io::Result<Option<Id>> {
        let mut bytes = Vec::new();
        let most = u64::try_from(MAX.saturating_add(1)).unwrap_or(u64::MAX);
        File::open(path)?.take(most).read_to_end(&mut bytes)?;
        if bytes.len() > MAX {
            return Ok(None);
        }
        let Ok(kept) = serde_json::from_slice::<Value>(&bytes) else {
            return Ok(None);
        };
        let id = |key: &str| kept.get(key).and_then(Value::as_str).and_then(Id::parse);
        Ok(id("message").filter(|_| id("channel") == Some(self.channel)))
    }

    pub fn save(&self, message: Id) -> io::Result<()> {
        let kept = json!({
            "channel": self.channel.to_string(),
            "message": message.to_string(),
        });
        self.write(FILE, kept.to_string().as_bytes())
    }

    /// Writes a temporary file, syncs it, renames it and syncs the folder.
    fn write(&self, name: &str, bytes: &[u8]) -> io::Result<()> {
        let temporary = self.folder.join(TEMPORARY);
        // One left by a crash is replaced, and nothing that is there is followed.
        match fs::remove_file(&temporary) {
            Err(error) if error.kind() != ErrorKind::NotFound => return Err(error),
            _ => {}
        }
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        fs::rename(&temporary, self.folder.join(name))?;
        File::open(&self.folder)?.sync_all()
    }
}
