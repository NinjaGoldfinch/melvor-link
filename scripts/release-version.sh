#!/usr/bin/env bash
# Prints the version of the bridge and the bot, from [workspace.package] in Cargo.toml. With a tag as the argument, fails unless the tag is
# `v` and that version.
#
#   scripts/release-version.sh [tag]
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-version: $1" >&2
  exit 1
}

[[ $# -le 1 ]] || fail "usage: release-version.sh [tag]"
manifest="$(dirname -- "${BASH_SOURCE[0]}")/../Cargo.toml"
[[ -f $manifest ]] || fail "Cargo.toml is missing"

section=''
version=''
while IFS= read -r line || [[ -n $line ]]; do
  if [[ $line == \[* ]]; then
    section=$line
  elif [[ $section == '[workspace.package]' && $line =~ ^version[[:space:]]*=[[:space:]]*\"([^\"]*)\"[[:space:]]*$ ]]; then
    version=${BASH_REMATCH[1]}
  fi
done < "$manifest"

# ninja-deploy on the server takes this form and no other.
[[ "v$version" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] \
  || fail "the version in Cargo.toml is not of the form 1.2.3 or 1.2.3-rc.1"
if [[ $# -eq 1 && $1 != "v$version" ]]; then
  fail "the tag is not v$version, the version in Cargo.toml"
fi
echo "$version"
