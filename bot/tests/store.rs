mod common;

use common::{Folder, channel, message};
use melvor_bot::Id;
use melvor_bot::store::{FILE, Store, TEMPORARY};
use std::fs;
use std::os::unix::fs::{PermissionsExt, symlink};
use std::path::Path;
use std::process::Command;
use std::sync::mpsc;
use std::time::Duration;

fn open(folder: &Path) -> Result<Option<Id>, &'static str> {
    Store::open(folder, channel()).map(|(_, message)| message)
}

#[test]
fn what_is_saved_is_read_again() {
    let folder = Folder::new();
    let (store, kept) = Store::open(&folder.0, channel()).unwrap();
    assert_eq!(kept, None);
    store.save(message()).unwrap();
    assert_eq!(open(&folder.0), Ok(Some(message())));
    // The probe and the temporary file are gone.
    assert_eq!(fs::read_dir(&folder.0).unwrap().count(), 1);
    let other = Id::parse("5").unwrap();
    assert_eq!(Store::open(&folder.0, other).unwrap().1, None);
}

#[test]
fn a_broken_file_holds_no_message() {
    let folder = Folder::new();
    let long = format!(r#"{{"channel":"1","x":"{}"}}"#, "a".repeat(2000));
    for text in [
        "",
        r#"{"channel":"11111"#,
        "nonsense",
        "[]",
        r#"{"channel":"111111111111111111","message":"1/../x"}"#,
        &long,
    ] {
        fs::write(folder.0.join(FILE), text).unwrap();
        assert_eq!(open(&folder.0), Ok(None), "{text}");
    }
}

#[test]
fn a_folder_that_cannot_be_written_stops_the_start() {
    let folder = Folder::new();
    assert!(open(&folder.0.join("missing")).is_err());
    fs::write(folder.0.join("file"), "").unwrap();
    assert!(open(&folder.0.join("file")).is_err());
    fs::set_permissions(&folder.0, fs::Permissions::from_mode(0o500)).unwrap();
    // Root can write all the same.
    if fs::write(folder.0.join("try"), "").is_err() {
        assert!(open(&folder.0).is_err());
    }
    fs::set_permissions(&folder.0, fs::Permissions::from_mode(0o700)).unwrap();
}

/// A FIFO would block whoever opens it, so this has a limit.
fn refused_in_time(folder: &Path) {
    let folder = folder.to_owned();
    let (sender, receiver) = mpsc::channel();
    std::thread::spawn(move || sender.send(open(&folder)));
    let opened = receiver
        .recv_timeout(Duration::from_secs(5))
        .expect("blocked");
    assert!(opened.is_err());
}

#[test]
fn something_else_in_the_files_place_stops_the_start() {
    let folder = Folder::new();
    let path = folder.0.join(FILE);
    fs::create_dir(&path).unwrap();
    refused_in_time(&folder.0);
    fs::remove_dir(&path).unwrap();
    let made = Command::new("mkfifo").arg(&path).status().unwrap();
    assert!(made.success());
    refused_in_time(&folder.0);
    fs::remove_file(&path).unwrap();
    fs::write(folder.0.join("elsewhere"), "{}").unwrap();
    symlink(folder.0.join("elsewhere"), &path).unwrap();
    refused_in_time(&folder.0);
}

#[test]
fn a_temporary_file_left_by_a_crash_is_replaced() {
    let folder = Folder::new();
    fs::write(folder.0.join(TEMPORARY), "half").unwrap();
    let (store, _) = Store::open(&folder.0, channel()).unwrap();
    fs::write(folder.0.join(TEMPORARY), "half").unwrap();
    store.save(message()).unwrap();
    assert_eq!(open(&folder.0), Ok(Some(message())));
}
