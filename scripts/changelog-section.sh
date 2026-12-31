#!/usr/bin/env bash
# Prints one version's lines of a changelog, such as mod/CHANGELOG.md. They are the release's notes.
#
#   scripts/changelog-section.sh <file> <version> [--or-none]
#
# With --or-none a version without a section prints nothing and is no failure. Every other check still holds.
#
# Fails, and prints nothing, when the version has no section, an empty one or two, when `## Unreleased` still
# holds lines, when the text is over 3,500 characters or when a `##` heading is neither `## Unreleased` nor
# like `## 1.2.3`.
set -euo pipefail
export LC_ALL=C

fail() {
  echo "changelog-section: $1" >&2
  exit 1
}

[[ $# -eq 2 || ($# -eq 3 && $3 == --or-none) ]] || fail "usage: changelog-section.sh <file> <version> [--or-none]"
file=$1
version=$2
or_none=${3:-}
[[ -f $file && -r $file ]] || fail "the changelog cannot be read"
number='(0|[1-9][0-9]*)'
[[ $version =~ ^$number\.$number\.$number$ ]] || fail "the version is not of the form 1.2.3"

current=''
sections=0
unreleased=''
lines=()
while IFS= read -r line || [[ -n $line ]]; do
  if [[ $line == '##'* && $line != '###'* ]]; then
    # A heading written another way would be missed without a word.
    [[ $line == '## Unreleased' || $line =~ ^'## '$number\.$number\.$number$ ]] \
      || fail "a heading is neither '## Unreleased' nor like '## 1.2.3': $(printf '%q' "${line:0:100}")"
    current=${line#'## '}
    if [[ $current == "$version" ]]; then
      sections=$((sections + 1))
    fi
  elif [[ $current == "$version" ]]; then
    lines+=("$line")
  elif [[ $current == Unreleased && ! $line =~ ^[[:space:]]*$ ]]; then
    unreleased=yes
  fi
done < "$file"

if [[ $sections -eq 0 && -n $or_none ]]; then
  [[ -z $unreleased ]] || fail "'## Unreleased' still holds lines"
  exit 0
fi
[[ $sections -ne 0 ]] || fail "there is no section for $version"
[[ $sections -eq 1 ]] || fail "there are two or more sections for $version"

first=0
last=$((${#lines[@]} - 1))
while [[ $first -le $last && ${lines[first]} =~ ^[[:space:]]*$ ]]; do
  first=$((first + 1))
done
while [[ $last -ge $first && ${lines[last]} =~ ^[[:space:]]*$ ]]; do
  last=$((last - 1))
done
[[ $first -le $last ]] || fail "the section for $version is empty"
[[ -z $unreleased ]] || fail "'## Unreleased' still holds lines"

text=${lines[first]}
for ((i = first + 1; i <= last; i++)); do
  text+=$'\n'${lines[i]}
done

# Characters, not bytes.
characters() {
  local LC_ALL=C.UTF-8
  echo "${#text}"
}
[[ $(characters) -le 3500 ]] || fail "the section for $version is over 3,500 characters"

printf '%s\n' "$text"
