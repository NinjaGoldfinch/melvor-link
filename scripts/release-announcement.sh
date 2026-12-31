#!/usr/bin/env bash
# Prints what deploy.yml posts to Discord about a version of the bot, as one line of JSON. It posts nothing.
#
#   scripts/release-announcement.sh <checkout folder> <tag> <repository address>
#
# The text is the version's section of bot/CHANGELOG.md in that folder: the path is fixed here, so that no
# other changelog can be posted. Without a section it prints nothing.
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-announcement: $1" >&2
  exit 1
}

[[ $# -eq 3 ]] || fail "usage: release-announcement.sh <checkout folder> <tag> <repository address>"
checkout=$1
tag=$2
repository=$3
number='(0|[1-9][0-9]*)'
[[ $tag =~ ^v$number\.$number\.$number$ ]] || fail "the tag is not like v1.2.3"
[[ $repository =~ ^https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ ]] \
  || fail "the repository's address is not like https://github.com/<owner>/<name>"
changelog=$checkout/bot/CHANGELOG.md
# A link could lead to another changelog.
[[ ! -L $checkout/bot && ! -L $changelog ]] || fail "the bot's changelog is a link"

version=${tag#v}
text=$("$(dirname -- "${BASH_SOURCE[0]}")/changelog-section.sh" "$changelog" "$version" --or-none)
[[ -n $text ]] || exit 0

jq -c -n --arg title "Bot $version" --arg url "$repository/blob/$tag/bot/CHANGELOG.md" --arg notes "$text" \
  '{embeds: [{title: $title, url: $url, description: $notes}], allowed_mentions: {parse: []}}'
