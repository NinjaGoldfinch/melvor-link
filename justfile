# `just check` is the gate. Run `just setup` once first, with network.
# Needs just, rustup, the .NET 10 SDK and the reference DLLs (see README.md).

# No build server may outlive a command: the factory runs these in throwaway sandboxes.
export MSBUILDDISABLENODEREUSE := "1"
export DOTNET_CLI_TELEMETRY_OPTOUT := "1"
export DOTNET_NOLOGO := "1"
# One MSBuild process (-m:1): its helpers talk over Unix sockets, which the implementer's
# sandbox blocks. The build then fails and prints no error.
flags := "-c Release -m:1 -p:UseSharedCompilation=false"

default:
    @just --list

setup:
    rustup toolchain install --no-self-update
    cargo fetch --locked
    dotnet restore MelvorLink.slnx --locked-mode

# The gate. Needs no network once `just setup` has run.
check: check-bridge check-mod check-mod-release no-game-files
    @echo "all gates passed"

check-bridge:
    cargo fmt --all --check
    cargo test --workspace --locked --offline
    cargo clippy --workspace --all-targets --locked --offline -- -D warnings

# The formatter's --folder reads the files without MSBuild, for the same reason as -m:1.
check-mod:
    dotnet format whitespace . --folder --verify-no-changes
    dotnet build MelvorLink.slnx --no-restore {{flags}}
    dotnet test mod/Core.Tests --no-build --no-restore -c Release

# What the mod's release scripts accept and refuse, so that a mistake shows before a tag.
check-mod-release:
    scripts/mod-release-test.sh

# The game's DLLs must never be committed.
no-game-files:
    @if git ls-files | grep -iE '\.dll$'; then echo "a DLL is tracked"; exit 1; fi
