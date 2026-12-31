#!/usr/bin/env bash
# Prints the notes of a release of the bridge and the bot: the two lines of release-changes.sh, which it
# reads from stdin, then each program's section of its changelog, or `No changes.`.
#
#   scripts/release-notes.sh <version> <bot changelog> <bridge changelog>
#
# Fails, and prints nothing, when neither changelog has a section for the version, when changelog-section.sh
# refuses one of them or when stdin is not those two lines.
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-notes: $1" >&2
  exit 1
}

[[ $# -eq 3 ]] || fail "usage: release-notes.sh <version> <bot changelog> <bridge changelog>"
version=$1
section="$(dirname -- "${BASH_SOURCE[0]}")/changelog-section.sh"

mapfile -t changes
what='(new|cannot tell whether it changed|(changed|no change) since v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?)'
[[ ${#changes[@]} -eq 2 && ${changes[0]} =~ ^Bridge:\ $what$ && ${changes[1]} =~ ^Bot:\ $what$ ]] \
  || fail "stdin is not the line for the bridge and the line for the bot"

bot=$("$section" "$2" "$version" --or-none)
bridge=$("$section" "$3" "$version" --or-none)
[[ -n $bot || -n $bridge ]] || fail "neither changelog has a section for $version"

printf '%s\n\n%s\n\n## Bot\n\n%s\n\n## Bridge\n\n%s\n' \
  "${changes[0]}" "${changes[1]}" "${bot:-No changes.}" "${bridge:-No changes.}"
