use melvor_bot::VERSION;
use melvor_bot::bridge::HttpSource;
use melvor_bot::discord::{HttpDiscord, client_config, roots};
use melvor_bot::log::Log;
use melvor_bot::settings::Settings;
use melvor_bot::store::Store;
use std::io::Write;
use std::process::ExitCode;
use tokio::net::TcpListener;
use tokio::signal::unix::{SignalKind, signal};

fn main() -> ExitCode {
    // The default hook prints the panic's message, which can hold received text or a token. `exit`, not
    // `abort`: a core file would hold the tokens.
    std::panic::set_hook(Box::new(|panic| {
        if let Some(at) = panic.location() {
            let _ = writeln!(
                std::io::stderr(),
                "melvor-bot: panic at {}:{}",
                at.file(),
                at.line()
            );
        }
        std::process::exit(1);
    }));
    match start() {
        Ok(()) => ExitCode::SUCCESS,
        Err(reason) => {
            let _ = writeln!(std::io::stderr(), "melvor-bot: {reason}");
            ExitCode::FAILURE
        }
    }
}

/// Every failure is told in fixed words: an error's own text could hold a value.
fn start() -> Result<(), String> {
    let settings =
        Settings::read(|name| std::env::var_os(name)).map_err(|error| error.to_string())?;
    let (store, message) = Store::open(&settings.state, settings.channel)?;
    let tls = client_config(roots()).ok_or("could not start")?;
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|_| "could not start")?;
    let ended = runtime.block_on(async {
        let mut terminate = signal(SignalKind::terminate()).map_err(|_| "could not start")?;
        let mut interrupt = signal(SignalKind::interrupt()).map_err(|_| "could not start")?;
        let listener = TcpListener::bind(settings.listen)
            .await
            .map_err(|_| "could not listen on MELVOR_BOT_LISTEN")?;
        let address = listener.local_addr().map_err(|_| "could not start")?;
        let log = Log::stderr();
        log.line(&format!(
            "melvor-bot {VERSION} started, listening on {address}"
        ));
        // The one place that gives the client Discord's own host.
        let discord = HttpDiscord::new(None, tls, settings.channel, settings.bot);
        let source = HttpSource {
            target: settings.card,
        };
        let stop = async {
            tokio::select! {
                _ = terminate.recv() => {}
                _ = interrupt.recv() => {}
            }
        };
        melvor_bot::run::run(listener, discord, source, store, message, log, stop)
            .await
            .map_err(str::to_owned)
    });
    // The system's name lookup runs on a thread of its own that cannot be stopped. Do not wait for it.
    runtime.shutdown_background();
    ended
}
