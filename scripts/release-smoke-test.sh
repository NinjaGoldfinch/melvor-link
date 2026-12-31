#!/usr/bin/env bash
# Starts a built program with made-up settings and checks what a release must do: the bridge on
# 127.0.0.1:18790, the bot on 127.0.0.1:18792. The bot gets no card, so it asks Discord for nothing.
#
#   scripts/release-smoke-test.sh <melvor-bridge|melvor-bot> <binary> <version>
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-smoke-test: $1" >&2
  exit 1
}

[[ $# -eq 3 ]] || fail "usage: release-smoke-test.sh <program> <binary> <version>"
program=$1
binary=$2
version=$3
case $program in
  melvor-bridge) prefix=MELVOR_BRIDGE_ ;;
  melvor-bot) prefix=MELVOR_BOT_ ;;
  *) fail "the program is neither melvor-bridge nor melvor-bot" ;;
esac
[[ -f $binary && -x $binary ]] || fail "the binary is not an executable file"
[[ -n $version ]] || fail "the version is empty"
# A bare name would be looked up on PATH.
[[ $binary == */* ]] || binary=./$binary

work=$(mktemp -d)
pid=''
cleanup() {
  if [[ -n $pid ]]; then
    kill -KILL "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
  rm -rf -- "$work"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

# Without settings: an error that names a variable.
status=0
timeout -k 2 10 env -i "$binary" > "$work/unset" 2>&1 || status=$?
[[ $status -ne 0 ]] || fail "without settings it exited with 0"
[[ $status -ne 124 && $status -ne 137 ]] || fail "without settings it did not exit"
grep -q "$prefix" "$work/unset" || fail "without settings its error names no variable"

running() {
  kill -0 "$pid" 2>/dev/null
}

# Nothing listens on port 9 of loopback.
if [[ $program == melvor-bridge ]]; then
  mod_token=smoke-test-mod-token-0123456789abcdef
  notify_token=smoke-test-notify-token-fedcba9876543210
  tokens=("$mod_token" "$notify_token")
  address=127.0.0.1:18790
  env -i \
    MELVOR_BRIDGE_TOKEN="$mod_token" \
    MELVOR_BRIDGE_NOTIFY_TOKEN="$notify_token" \
    MELVOR_BRIDGE_NOTIFY_URL=http://127.0.0.1:9/v1/events \
    MELVOR_BRIDGE_LISTEN="$address" \
    "$binary" > "$work/output" 2>&1 &
  pid=$!
else
  bot_token=smoke-test-bot-token-0123456789abcdef
  card_token=smoke-test-card-token-fedcba9876543210
  tokens=("$bot_token" "$card_token")
  address=127.0.0.1:18792
  mkdir -- "$work/state"
  env -i \
    MELVOR_BOT_DISCORD_TOKEN="$bot_token" \
    MELVOR_BOT_CHANNEL=1000000000000000001 \
    MELVOR_BOT_CARD_URL=http://127.0.0.1:9/card \
    MELVOR_BOT_CARD_TOKEN="$card_token" \
    MELVOR_BOT_LISTEN="$address" \
    STATE_DIRECTORY="$work/state" \
    "$binary" > "$work/output" 2>&1 &
  pid=$!
fi

deadline=$((SECONDS + 15))
until health=$(curl --silent --fail --noproxy '*' --max-time 2 "http://$address/healthz"); do
  running || { cat "$work/output" >&2; fail "it stopped before it answered"; }
  [[ $SECONDS -lt $deadline ]] || { cat "$work/output" >&2; fail "no answer within 15 seconds"; }
  sleep 0.2
done
[[ $health == "{\"ok\":true,\"version\":\"$version\"}" ]] || fail "/healthz did not give ok and version $version"

if [[ $program == melvor-bridge ]]; then
  origin=$(curl --silent --noproxy '*' --max-time 2 --output /dev/null --write-out '%{http_code}' \
    --header 'Origin: http://example.com' "http://$address/") || fail "no answer to a request with an Origin"
  [[ $origin == 403 ]] || fail "a request with an Origin got $origin, not 403"
fi

# Another program on the port must not be able to pass the test for this one.
running || { cat "$work/output" >&2; fail "it was gone when the answers were read"; }

kill -TERM "$pid"
deadline=$((SECONDS + 10))
while running; do
  # The EXIT trap sends SIGKILL.
  [[ $SECONDS -lt $deadline ]] || fail "it did not stop within 10 seconds of SIGTERM"
  sleep 0.2
done
status=0
wait "$pid" || status=$?
pid=''
[[ $status -eq 0 ]] || { cat "$work/output" >&2; fail "after SIGTERM it exited with $status, not 0"; }

# The output is not shown here: it would hold the token.
for token in "${tokens[@]}"; do
  if grep -qF -e "$token" "$work/unset" "$work/output"; then
    fail "a token is in its output"
  fi
done
if [[ $program == melvor-bot ]]; then
  # Every outcome of a request to Discord logs a line with its name, and a refused one keeps no message.
  if grep -q 'Discord' "$work/output"; then
    fail "it asked Discord for something"
  fi
  [[ ! -e $work/state/message.json ]] || fail "it kept a message"
fi
echo "release-smoke-test: $program passed"
