//! The built program, on loopback with the real clock. It is never given a bridge that answers: with a card it
//! would call the real Discord.

mod common;

use common::{BOT_TOKEN, CARD_TOKEN, CHANNEL, Folder};
use melvor_bot::VERSION;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::Path;
use std::process::{Child, ChildStderr, Command, Stdio};
use std::sync::mpsc;
use std::time::{Duration, Instant};

const WAIT: Duration = Duration::from_secs(5);

/// Killed and reaped on every path, a panic included.
struct Program(Child);

impl Drop for Program {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

/// The program with a dead bridge, and its error stream line by line.
fn start(state: &Path, listen: &str) -> (Program, mpsc::Receiver<String>) {
    let dead = TcpListener::bind("127.0.0.1:0").expect("no loopback");
    let url = format!("http://{}/card", dead.local_addr().unwrap());
    drop(dead);
    let child = Command::new(env!("CARGO_BIN_EXE_melvor-bot"))
        .env_clear()
        .env("MELVOR_BOT_DISCORD_TOKEN", BOT_TOKEN)
        .env("MELVOR_BOT_CHANNEL", CHANNEL)
        .env("MELVOR_BOT_CARD_URL", url)
        .env("MELVOR_BOT_CARD_TOKEN", CARD_TOKEN)
        .env("MELVOR_BOT_LISTEN", listen)
        .env("STATE_DIRECTORY", state)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    let mut program = Program(child);
    let stderr: ChildStderr = program.0.stderr.take().unwrap();
    let (sender, lines) = mpsc::channel();
    // Ends when the program does, or is killed.
    std::thread::spawn(move || {
        for line in BufReader::new(stderr).lines().map_while(Result::ok) {
            if sender.send(line).is_err() {
                break;
            }
        }
    });
    (program, lines)
}

/// All that is left of the output of a program that ends by itself.
fn rest(lines: &mpsc::Receiver<String>) -> String {
    let mut text = String::new();
    loop {
        match lines.recv_timeout(WAIT) {
            Ok(line) => text = text + &line + "\n",
            Err(mpsc::RecvTimeoutError::Disconnected) => return text,
            Err(mpsc::RecvTimeoutError::Timeout) => panic!("the program runs on: {text}"),
        }
    }
}

fn no_token(text: &str) {
    assert!(
        !text.contains(BOT_TOKEN) && !text.contains(CARD_TOKEN),
        "{text}"
    );
}

#[test]
fn it_answers_healthz_with_the_bridge_down_and_ends_after_sigterm() {
    let folder = Folder::new();
    let (mut program, lines) = start(&folder.0, "127.0.0.1:0");
    let first = lines.recv_timeout(WAIT).expect("no start line");
    let address = first
        .strip_prefix(&format!("melvor-bot {VERSION} started, listening on "))
        .expect("no start line");
    let mut stream = TcpStream::connect(address).unwrap();
    stream.set_read_timeout(Some(WAIT)).unwrap();
    stream
        .write_all(b"GET /healthz HTTP/1.1\r\nHost: bot.test\r\n\r\n")
        .unwrap();
    let mut answer = String::new();
    stream.read_to_string(&mut answer).unwrap();
    let body = format!(r#"{{"ok":true,"version":"{VERSION}"}}"#);
    assert!(answer.ends_with(&body), "{answer}");
    let fault = lines.recv_timeout(WAIT).expect("no line for the bridge");
    assert!(fault.contains("The bridge gave no answer"), "{fault}");

    let asked = Instant::now();
    let killed = Command::new("kill")
        .args(["-TERM", &program.0.id().to_string()])
        .status()
        .unwrap();
    assert!(killed.success());
    let text = first.clone() + "\n" + &fault + "\n" + &rest(&lines);
    assert!(program.0.wait().unwrap().success());
    assert!(asked.elapsed() < WAIT);
    no_token(&text);
}

fn fails(state: &Path, listen: &str, reason: &str) {
    let (mut program, lines) = start(state, listen);
    let text = rest(&lines);
    assert!(!program.0.wait().unwrap().success());
    assert!(text.contains(reason), "{text}");
    assert!(!text.contains("started, listening"), "{text}");
    no_token(&text);
}

#[test]
fn a_taken_address_and_an_unwritable_folder_fail_the_start() {
    let folder = Folder::new();
    let taken = TcpListener::bind("127.0.0.1:0").expect("no loopback");
    let address = taken.local_addr().unwrap().to_string();
    fails(&folder.0, &address, "MELVOR_BOT_LISTEN");
    fails(&folder.0.join("missing"), "127.0.0.1:0", "STATE_DIRECTORY");
}
