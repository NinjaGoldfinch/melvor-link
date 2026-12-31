#!/usr/bin/env bash
# Reads a commit's statuses on stdin, as `gh api --paginate repos/<repository>/commits/<id>/statuses` prints
# them, and prints `true` when a successful `prod-bot/deployed` is among them, else `false`. deploy.yml asks
# before a deploy of the bot: only the first one of a commit is announced.
#
#   scripts/release-deployed-before.sh < statuses.json
#
# Fails for anything but one or more arrays of objects, so that a failed call does not look like a first
# deploy.
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-deployed-before: $1" >&2
  exit 1
}

[[ $# -eq 0 ]] || fail "usage: release-deployed-before.sh < statuses.json"

# --paginate prints one array for each page, one after another: -s reads them all.
answer=$(jq -r -s '
  if length == 0 or any(.[]; type != "array") then error("not a list of statuses") else add end
  | if any(.[]; type != "object") then error("not a list of statuses") else . end
  | any(.[]; .context == "prod-bot/deployed" and .state == "success")
') || fail "stdin is not a commit's statuses"
[[ $answer == true || $answer == false ]] || fail "jq gave no answer"
echo "$answer"
