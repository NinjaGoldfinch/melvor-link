#!/usr/bin/env bash
# Prints what a release changes for each program since the `v*` tag before it, for the release's notes:
#
#   Bridge: changed since v0.5.0
#   Bot: no change since v0.5.0
#
#   scripts/release-changes.sh <commit>
#
# Run it anywhere in the repository's working tree. A program changed when its folder did, or when what both are built with did:
# Cargo.lock and Cargo.toml, apart from the two programs' own version, and rust-toolchain.toml. When git
# cannot tell, it says so and does not fail: the release goes on.
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-changes: $1" >&2
  exit 1
}

# Both programs get the same answer, and the script ends.
both() {
  printf 'Bridge: %s\nBot: %s\n' "$1" "$1"
  exit 0
}

unknown() {
  echo "release-changes: warning: $1" >&2
  both 'cannot tell whether it changed'
}

[[ $# -eq 1 && -n $1 ]] || fail "usage: release-changes.sh <commit>"

# In this order: `git describe` says the same for a shallow clone and for a commit without a parent.
shallow=$(git rev-parse --is-shallow-repository) || unknown "git cannot read the repository"
[[ $shallow == false ]] || unknown "the repository is a shallow clone"
# The paths below are from the root: from a subfolder git would find none of them, and say `new`.
root=$(git rev-parse --show-toplevel) || unknown "the repository has no working tree"
cd -- "$root" || unknown "the repository's root folder cannot be entered"
commit=$(git rev-parse --verify --quiet --end-of-options "$1^{commit}") || unknown "the commit cannot be read"
parents=$(git rev-list --parents --max-count=1 "$commit") || unknown "the commit's parents cannot be read"
[[ $parents == *' '* ]] || both new
tags=$(git tag --merged "$commit^" --list 'v[0-9]*') || unknown "the tags cannot be read"
[[ -n $tags ]] || both new
tag=$(git describe --tags --abbrev=0 --match 'v[0-9]*' "$commit^") || unknown "the earlier tag cannot be found"
[[ $tag =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || unknown "the earlier tag is not a release's"

# The two programs' own version lines in Cargo.lock.
lock_without_versions() {
  local line own=''
  while IFS= read -r line || [[ -n $line ]]; do
    if [[ -n $own && $line == 'version = '* ]]; then
      own=''
      continue
    fi
    own=''
    if [[ $line =~ ^'name = "'(melvor-bridge|melvor-bot)'"'$ ]]; then
      own=yes
    fi
    printf '%s\n' "$line"
  done
}

# Their version in the root Cargo.toml.
manifest_without_version() {
  local line section=''
  while IFS= read -r line || [[ -n $line ]]; do
    if [[ $line == \[* ]]; then
      section=$line
    elif [[ $section == '[workspace.package]' && $line =~ ^version[[:space:]]*= ]]; then
      continue
    fi
    printf '%s\n' "$line"
  done
}

# 0: the same, 1: different, 2: cannot tell. The second argument filters what is compared.
compare() {
  local file=$1 filter=$2 before after listed_before listed_after
  listed_before=$(git ls-tree --name-only "$tag" -- "$file") || return 2
  listed_after=$(git ls-tree --name-only "$commit" -- "$file") || return 2
  [[ -n $listed_before || -n $listed_after ]] || return 0
  [[ -n $listed_before && -n $listed_after ]] || return 1
  before=$(git cat-file blob "$tag:$file" | "$filter") || return 2
  after=$(git cat-file blob "$commit:$file" | "$filter") || return 2
  [[ $before == "$after" ]] || return 1
}

shared=0
for pair in 'Cargo.lock lock_without_versions' 'Cargo.toml manifest_without_version' 'rust-toolchain.toml cat'; do
  result=0
  compare "${pair% *}" "${pair#* }" || result=$?
  # A difference that is certain counts for more than a file that cannot be read.
  if [[ $result -eq 1 ]]; then
    shared=1
  elif [[ $result -ne 0 && $shared -eq 0 ]]; then
    shared=2
  fi
done

answer() {
  local folder=$1 listed result=0
  listed=$(git ls-tree --name-only "$tag" -- "$folder") || result=2
  if [[ $result -eq 0 && -z $listed ]]; then
    echo new
    return
  fi
  if [[ $result -eq 0 ]]; then
    git diff --quiet "$tag" "$commit" -- "$folder" || result=$?
  fi
  if [[ $result -eq 1 || $shared -eq 1 ]]; then
    echo "changed since $tag"
  elif [[ $result -eq 0 && $shared -eq 0 ]]; then
    echo "no change since $tag"
  else
    echo "release-changes: warning: git cannot compare $folder with $tag" >&2
    echo 'cannot tell whether it changed'
  fi
}

bridge=$(answer bridge)
bot=$(answer bot)
printf 'Bridge: %s\nBot: %s\n' "$bridge" "$bot"
