#!/usr/bin/env bash
# Checks the files of a release before they are published: another job can replace the artifact that carries
# them, but not the digests that the build gave as its outputs.
#
#   scripts/release-check.sh <directory> <bridge digest> <bot digest> <notes digest>
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-check: $1" >&2
  exit 1
}

[[ $# -eq 4 ]] || fail "usage: release-check.sh <directory> <bridge digest> <bot digest> <notes digest>"
directory=$1
bridge_digest=$2
bot_digest=$3
notes_digest=$4
for digest in "$bridge_digest" "$bot_digest" "$notes_digest"; do
  [[ $digest =~ ^[0-9a-f]{64}$ ]] || fail "a digest is not 64 lower-case hex characters"
done
cd -- "$directory" || fail "the directory cannot be entered"

bridge=melvor-bridge-x86_64-linux.tar.gz
bot=melvor-bot-x86_64-linux.tar.gz
shopt -s nullglob dotglob
for file in *; do
  [[ $file == "$bridge" || $file == "$bot" || $file == SHA256SUMS || $file == notes.md ]] \
    || fail "the directory holds another file: $(printf '%q' "${file:0:100}")"
done
for file in "$bridge" "$bot" SHA256SUMS notes.md; do
  [[ ! -L $file && -f $file ]] || fail "$file is not a regular file"
done

printf '%s  %s\n%s  %s\n' "$bridge_digest" "$bridge" "$bot_digest" "$bot" | cmp -s - SHA256SUMS \
  || fail "SHA256SUMS is not the two tarballs with the digests that build gave"
sha256sum --check --strict --quiet SHA256SUMS || fail "a tarball does not match SHA256SUMS"
sum=$(sha256sum notes.md)
[[ ${sum%% *} == "$notes_digest" ]] || fail "the notes do not match the digest that build gave"
