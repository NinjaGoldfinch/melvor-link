use melvor_bridge::VERSION;
use melvor_bridge::hub::HttpHub;
use melvor_bridge::log::Log;
use melvor_bridge::server::Bridge;
use melvor_bridge::settings::Settings;
use std::io::Write;
use std::process::ExitCode;
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use tokio::net::TcpListener;
use tokio::signal::unix::{SignalKind, signal};

fn main() -> ExitCode {
    // The default hook prints the panic's message, which can hold received text or a token. `exit`, not
    // `abort`: a core file would hold the tokens.
    std::panic::set_hook(Box::new(|panic| {
        if let Some(at) = panic.location() {
            let _ = writeln!(
                std::io::stderr(),
                "melvor-bridge: panic at {}:{}",
                at.file(),
                at.line()
            );
        }
        std::process::exit(1);
    }));
    match start() {
        Ok(()) => ExitCode::SUCCESS,
        Err(reason) => {
            let _ = writeln!(std::io::stderr(), "melvor-bridge: {reason}");
            ExitCode::FAILURE
        }
    }
}

/// Every failure is told in fixed words: an error's own text could hold a value.
fn start() -> Result<(), String> {
    let settings =
        Settings::read(|name| std::env::var_os(name)).map_err(|error| error.to_string())?;
    // The year 10000 is where `occurred_at` ends.
    let started = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .ok()
        .filter(|since| *since < Duration::from_secs(253_000_000_000))
        .ok_or("the clock is wrong")?;
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|_| "could not start")?;
    runtime.block_on(async {
        let mut terminate = signal(SignalKind::terminate()).map_err(|_| "could not start")?;
        let mut interrupt = signal(SignalKind::interrupt()).map_err(|_| "could not start")?;
        let listener = TcpListener::bind(settings.listen)
            .await
            .map_err(|_| "could not listen on MELVOR_BRIDGE_LISTEN")?;
        let card_listener = match &settings.card {
            Some(card) => Some(
                TcpListener::bind(card.listen)
                    .await
                    .map_err(|_| "could not listen on MELVOR_BRIDGE_CARD_LISTEN")?,
            ),
            None => None,
        };
        let log = Log::stderr();
        log.line(&format!(
            "melvor-bridge {VERSION} started, listening on {}",
            settings.listen
        ));
        if let Some(card) = &settings.card {
            log.line(&format!("The card is on {}.", card.listen));
        }
        let bridge = Bridge::new(
            settings.token,
            settings.players,
            settings.discord,
            settings.card.map(|card| card.token),
            settings.gone_after,
            started,
            log,
        );
        let hub = HttpHub {
            target: settings.notify,
        };
        let stop = async {
            tokio::select! {
                _ = terminate.recv() => {}
                _ = interrupt.recv() => {}
            }
        };
        bridge
            .run(listener, card_listener, hub, stop)
            .await
            .map_err(str::to_owned)
    })
}
