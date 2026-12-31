#!/usr/bin/env bash
# Tries what the release scripts of the bridge and the bot must accept and refuse. release.yml runs it.
#
#   scripts/release-test.sh              needs shellcheck, git and jq
#   scripts/release-test.sh without-jq   for a machine without jq: leaves out the announcement's text and
#                                        the rollback's question
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-test: $1" >&2
  exit 1
}

[[ $# -eq 0 || ($# -eq 1 && $1 == without-jq) ]] || fail "usage: release-test.sh [without-jq]"
with_jq=yes
[[ $# -eq 0 ]] || with_jq=''
for tool in shellcheck git ${with_jq:+jq}; do
  command -v "$tool" > /dev/null || fail "$tool is missing"
done

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
scripts=$root/scripts
shellcheck "$scripts"/release-*.sh "$scripts/changelog-section.sh"

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

# The command must fail and give this line on stderr: any failure would pass a test of the status alone.
refused() {
  local message=$1
  shift
  if "$@" > "$work/stdout" 2> "$work/stderr"; then
    fail "not refused: $*"
  fi
  grep -qxF -e "$message" "$work/stderr" || {
    cat "$work/stdout" "$work/stderr" >&2
    fail "not refused with '$message': $*"
  }
}

# The command must succeed and print exactly these lines.
gives() {
  local expected=$1
  shift
  "$@" > "$work/stdout" 2> "$work/stderr" || {
    cat "$work/stderr" >&2
    fail "refused: $*"
  }
  if [[ -z $expected ]]; then
    [[ ! -s $work/stdout ]] || fail "printed something: $*"
  else
    printf '%s\n' "$expected" | cmp -s - "$work/stdout" || {
      cat "$work/stdout" >&2
      fail "did not print exactly what was expected: $*"
    }
  fi
}

# The tag.
version=$("$scripts/release-version.sh")
wrong_tag="release-version: the tag is not v$version, the version in Cargo.toml"
for tag in v0.0.0-wrong "$version" ''; do
  refused "$wrong_tag" "$scripts/release-version.sh" "$tag"
done
gives "$version" "$scripts/release-version.sh" "v$version"

# Packaging. A real program that is not a link, so that only the input under test is wrong.
program=$work/program
cp /bin/true "$program"
package=$scripts/release-package.sh
commit=0123456789abcdef0123456789abcdef01234567
built_at=2026-01-01T00:00:00Z
wrong_name="release-package: the program is neither melvor-bridge nor melvor-bot"
for name in melvor-mod '' ../melvor-bot; do
  refused "$wrong_name" "$package" "$name" "$program" "$version" "$commit" "$built_at" "$work/out"
  refused "release-smoke-test: the program is neither melvor-bridge nor melvor-bot" \
    "$scripts/release-smoke-test.sh" "$name" "$program" "$version"
done
mkdir -- "$work/full"
touch -- "$work/full/file"
for name in melvor-bridge melvor-bot; do
  refused "release-package: the commit is not 40 or 64 lower-case hex characters: not-a-commit" \
    "$package" "$name" "$program" "$version" not-a-commit "$built_at" "$work/out"
  [[ ! -e $work/out ]] || fail "a refused package left files"
  refused "release-package: the output directory is not empty" \
    "$package" "$name" "$program" "$version" "$commit" "$built_at" "$work/full"
  [[ $(ls -A -- "$work/full") == file ]] || fail "a refused package changed the directory"

  "$package" "$name" "$program" "$version" "$commit" "$built_at" "$work/$name" > /dev/null
  asset=$name-x86_64-linux.tar.gz
  (cd -- "$work/$name" && sha256sum --check --strict --quiet SHA256SUMS) || fail "$name: wrong SHA256SUMS"
  [[ $(wc -l < "$work/$name/SHA256SUMS") -eq 1 ]] || fail "$name: SHA256SUMS does not have one line"
  listing=$(tar --list --verbose --numeric-owner --file="$work/$name/$asset" | while read -r mode owner _ _ _ path; do
    echo "$mode $owner $path"
  done)
  [[ $listing == "drwxr-xr-x 0/0 $name/
-rwxr-xr-x 0/0 $name/$name
-rw-r--r-- 0/0 $name/version.json" ]] || fail "$name: the tarball's layout is wrong: $listing"
  gives "{\"version\":\"$version\",\"commit\":\"$commit\",\"built_at\":\"$built_at\"}" \
    tar --extract --to-stdout --file="$work/$name/$asset" "$name/version.json"
done

# The files of a release, as the release job finds them.
check=$scripts/release-check.sh
bridge_asset=melvor-bridge-x86_64-linux.tar.gz
bot_asset=melvor-bot-x86_64-linux.tar.gz
good=$work/good
mkdir -- "$good"
cp -- "$work/melvor-bridge/$bridge_asset" "$work/melvor-bot/$bot_asset" "$good"
cat -- "$work/melvor-bridge/SHA256SUMS" "$work/melvor-bot/SHA256SUMS" > "$good/SHA256SUMS"
echo notes > "$good/notes.md"
digest() {
  local sum
  sum=$(sha256sum -- "$1")
  echo "${sum%% *}"
}
bridge_digest=$(digest "$good/$bridge_asset")
bot_digest=$(digest "$good/$bot_asset")
notes_digest=$(digest "$good/notes.md")
other=$(printf '%064d' 0)
gives '' "$check" "$good" "$bridge_digest" "$bot_digest" "$notes_digest"

sums_wrong="release-check: SHA256SUMS is not the two tarballs with the digests that build gave"
notes_wrong="release-check: the notes do not match the digest that build gave"
refused "$sums_wrong" "$check" "$good" "$other" "$bot_digest" "$notes_digest"
refused "$sums_wrong" "$check" "$good" "$bridge_digest" "$other" "$notes_digest"
refused "$notes_wrong" "$check" "$good" "$bridge_digest" "$bot_digest" "$other"
refused "release-check: a digest is not 64 lower-case hex characters" \
  "$check" "$good" "$bridge_digest" '' "$notes_digest"

# A copy of the good files, to change one thing in.
fresh() {
  rm -rf -- "$work/changed"
  cp -R -- "$good" "$work/changed"
}
refused_files() {
  refused "release-check: $1" "$check" "$work/changed" "$bridge_digest" "$bot_digest" "$notes_digest"
}
sums_refused=${sums_wrong#release-check: }
bridge_line=$(< "$work/melvor-bridge/SHA256SUMS")
bot_line=$(< "$work/melvor-bot/SHA256SUMS")
fresh
printf '%s\n%s\n' "$bot_line" "$bridge_line" > "$work/changed/SHA256SUMS"
refused_files "$sums_refused"
printf '%s\n' "$bridge_line" > "$work/changed/SHA256SUMS"
refused_files "$sums_refused"
printf '%s\n%s\n%s\n' "$bridge_line" "$bot_line" "$other  third" > "$work/changed/SHA256SUMS"
refused_files "$sums_refused"
fresh
echo more >> "$work/changed/$bot_asset"
refused_files "a tarball does not match SHA256SUMS"
fresh
echo more >> "$work/changed/notes.md"
refused_files "${notes_wrong#release-check: }"
fresh
touch -- "$work/changed/fifth"
refused_files "the directory holds another file: fifth"
fresh
mv -- "$work/changed/notes.md" "$work/linked-notes"
ln -s -- "$work/linked-notes" "$work/changed/notes.md"
refused_files "notes.md is not a regular file"

# The notes.
notes=$scripts/release-notes.sh
lines=$'Bridge: no change since v0.5.0\nBot: changed since v0.5.0'
mkdir -p -- "$work/tag/bot" "$work/tag/bridge"
bot_log=$work/tag/bot/CHANGELOG.md
bridge_log=$work/tag/bridge/CHANGELOG.md
printf '# Bot\n\n## 1.2.3\n\n- A line of the bot.\n\n## 1.2.2\n\n- Older.\n' > "$bot_log"
printf '# Bridge\n\n## 1.2.3\n\n- A line of the bridge.\n\n## 1.2.1\n\n- Older.\n' > "$bridge_log"
notes_of() {
  printf '%s\n' "$lines" | "$notes" "$1" "$bot_log" "$bridge_log"
}
start=$'Bridge: no change since v0.5.0\n\nBot: changed since v0.5.0\n\n## Bot\n\n'
gives "$start"$'- A line of the bot.\n\n## Bridge\n\n- A line of the bridge.' notes_of 1.2.3
gives "$start"$'- Older.\n\n## Bridge\n\nNo changes.' notes_of 1.2.2
gives "$start"$'No changes.\n\n## Bridge\n\n- Older.' notes_of 1.2.1
refused "release-notes: neither changelog has a section for 9.9.9" notes_of 9.9.9
for log in "$bot_log" "$bridge_log"; do
  cp -- "$log" "$work/kept"
  printf '\n## Unreleased\n\n- Not yet.\n' >> "$log"
  refused "changelog-section: '## Unreleased' still holds lines" notes_of 1.2.3
  [[ ! -s $work/stdout ]] || fail "refused notes were printed"
  cp -- "$work/kept" "$log"
done
wrong_lines="release-notes: stdin is not the line for the bridge and the line for the bot"
for input in '' $'Bridge: new\n' $'Bridge: new\nBot: new\nmore\n' $'Bot: new\nBridge: new\n' \
  $'Bridge: new\nBot: changed\n'; do
  printf '%s' "$input" > "$work/input"
  refused "$wrong_lines" "$notes" 1.2.3 "$bot_log" "$bridge_log" < "$work/input"
  [[ ! -s $work/stdout ]] || fail "refused notes were printed"
done
for input in $'Bridge: new\nBot: new' $'Bridge: cannot tell whether it changed\nBot: changed since v0.5.0'; do
  printf '%s\n' "$input" | "$notes" 1.2.3 "$bot_log" "$bridge_log" > /dev/null || fail "refused good lines: $input"
done

# The repository's own changelogs. Without the lines under `## Unreleased`: those are normal between two
# releases, and only a tag refuses them.
for part in bot bridge; do
  unreleased=''
  while IFS= read -r line || [[ -n $line ]]; do
    if [[ $line == '## '* ]]; then
      unreleased=''
      [[ $line != '## Unreleased' ]] || unreleased=yes
    elif [[ -n $unreleased ]]; then
      continue
    fi
    printf '%s\n' "$line"
  done < "$root/$part/CHANGELOG.md" > "$work/own-$part.md"
done
printf '%s\n' "$lines" | "$notes" "$version" "$work/own-bot.md" "$work/own-bridge.md" > /dev/null \
  || fail "the changelogs have no good notes for $version"

# What changed since the earlier tag, in repositories made here.
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_COMMON_DIR

# Parts of a `git fast-import` stream. A commit follows the one before it in the same stream.
new_commit() {
  printf 'commit refs/heads/main\nmark :%s\ncommitter T <t@example.invalid> 0 +0000\ndata 0\n' "$1"
}
file() {
  printf 'M 100644 inline %s\ndata <<END_OF_FILE\n%s\nEND_OF_FILE\n' "$1" "$2"
}
tag_at() {
  printf 'reset refs/tags/%s\nfrom :%s\n\n' "$1" "$2"
}

# The lock file: the two programs' version, another package's version and a dependency of the bot's.
lock() {
  printf '[[package]]\nname = "melvor-bot"\nversion = "%s"\ndependencies = [%s]\n\n' "$1" "$3"
  printf '[[package]]\nname = "melvor-bridge"\nversion = "%s"\n\n' "$1"
  printf '[[package]]\nname = "other"\nversion = "%s"\n' "$2"
}
manifest() {
  printf '[workspace.package]\nversion = "%s"\n\n[profile.release]\nlto = %s\n' "$1" "$2"
}
# The first commit, with everything.
base() {
  new_commit 1
  file bridge/a one
  file bot/a one
  file Cargo.toml "$(manifest 1.0.0 false)"
  file Cargo.lock "$(lock 1.0.0 1.0.0 '"other"')"
  file rust-toolchain.toml 'channel = "1"'
}
# A new repository from the stream on stdin.
repository() {
  rm -rf -- "$work/repository"
  git init --quiet --initial-branch=main "$work/repository"
  git -C "$work/repository" fast-import --quiet
}
# The two lines for the newest commit of the repository in this folder.
changes_in() {
  (cd -- "$1" && "$scripts/release-changes.sh" main)
}
says() {
  gives "Bridge: $1"$'\n'"Bot: $2" changes_in "$work/repository"
}
# The first commit, tagged v1.0.0, then one that changes this file.
one_change() {
  {
    base
    tag_at v1.0.0 1
    new_commit 2
    file "$1" "$2"
  } | repository
}
same='no change since v1.0.0'
changed='changed since v1.0.0'
unsure='cannot tell whether it changed'

base | repository
says new new
{
  base
  new_commit 2
  file bot/a two
} | repository
says new new
one_change bot/a two
says "$same" "$changed"
one_change bridge/a two
says "$changed" "$same"
one_change Cargo.lock "$(lock 1.1.0 1.0.0 '"other"')"
says "$same" "$same"
one_change Cargo.toml "$(manifest 1.1.0 false)"
says "$same" "$same"
one_change Cargo.lock "$(lock 1.0.0 1.1.0 '"other"')"
says "$changed" "$changed"
one_change Cargo.lock "$(lock 1.0.0 1.0.0 '')"
says "$changed" "$changed"
one_change Cargo.toml "$(manifest 1.0.0 true)"
says "$changed" "$changed"
one_change rust-toolchain.toml 'channel = "2"'
says "$changed" "$changed"
# From a subfolder the answer is the same.
one_change bridge/a two
git -C "$work/repository" reset --quiet --hard main
gives "Bridge: $changed"$'\n'"Bot: $same" changes_in "$work/repository/bridge"

# A git object that cannot be read, in a repository that is not shallow: never `no change`. So small an
# import leaves loose objects, one file each.
delete_object() {
  local id
  id=$(git -C "$work/repository" rev-parse --verify "$1")
  rm -- "$work/repository/.git/objects/${id:0:2}/${id:2}"
}
# The bridge's folder of the earlier tag, which git reads to compare the two.
one_change bridge/a two
delete_object v1.0.0:bridge
says "$unsure" "$same"
grep -qF 'cannot compare bridge' "$work/stderr" || fail "an unreadable folder gave no warning"
# A shared file of the earlier tag. Only the programs' version differs, so it would be no change.
one_change Cargo.lock "$(lock 1.1.0 1.0.0 '"other"')"
delete_object v1.0.0:Cargo.lock
says "$unsure" "$unsure"

# The release's own tag does not count, a mod's tag is passed over and an annotated tag is taken.
{
  base
  printf 'tag v1.0.0\nfrom :1\ntagger T <t@example.invalid> 0 +0000\ndata 0\n'
  new_commit 2
  file bot/a two
  tag_at mod-v9.0.0 2
  new_commit 3
  file mod/a one
  tag_at v1.1.0 3
} | repository
says "$same" "$changed"
git clone --quiet --depth 1 "file://$work/repository" "$work/shallow"
gives "Bridge: $unsure"$'\n'"Bot: $unsure" changes_in "$work/shallow"
grep -qF 'shallow' "$work/stderr" || fail "a shallow clone gave no warning"
mkdir -- "$work/no-repository"
GIT_CEILING_DIRECTORIES=$work gives "Bridge: $unsure"$'\n'"Bot: $unsure" changes_in "$work/no-repository"

# A folder that the earlier tag lacks.
{
  new_commit 1
  file bridge/a one
  tag_at v1.0.0 1
  new_commit 2
  file bot/a one
} | repository
says "$same" new

# The announcement refuses a link, which could lead to the bridge's changelog. It needs no jq for that.
announcement=$scripts/release-announcement.sh
address=https://github.com/owner/name
linked="release-announcement: the bot's changelog is a link"
mkdir -p -- "$work/linked-file/bot" "$work/linked-folder"
ln -s -- "$bridge_log" "$work/linked-file/bot/CHANGELOG.md"
ln -s -- "$work/tag/bridge" "$work/linked-folder/bot"
for checkout in "$work/linked-file" "$work/linked-folder"; do
  refused "$linked" "$announcement" "$checkout" v1.2.3 "$address"
  [[ ! -s $work/stdout ]] || fail "a refused announcement was printed"
done

if [[ -z $with_jq ]]; then
  echo "release-test: passed, without the parts that need jq"
  exit 0
fi

# The announcement's text. Both changelogs are there, with different lines for the same version.
gives '{"embeds":[{"title":"Bot 1.2.3","url":"https://github.com/owner/name/blob/v1.2.3/bot/CHANGELOG.md","description":"- A line of the bot."}],"allowed_mentions":{"parse":[]}}' \
  "$announcement" "$work/tag" v1.2.3 "$address"
if grep -qF 'bridge' "$work/stdout"; then
  fail "a line of the bridge's is in the announcement"
fi
gives '' "$announcement" "$work/tag" v1.2.1 "$address"
for tag in 1.2.3 v1.2 mod-v1.2.3 v1.2.3-rc.1; do
  refused "release-announcement: the tag is not like v1.2.3" "$announcement" "$work/tag" "$tag" "$address"
done
for wrong in http://github.com/owner/name https://example.com/owner/name "$address/more" ''; do
  refused "release-announcement: the repository's address is not like https://github.com/<owner>/<name>" \
    "$announcement" "$work/tag" v1.2.3 "$wrong"
done

# Whether the commit was deployed with prod-bot before, from statuses in the API's form.
before=$scripts/release-deployed-before.sh
status() {
  printf '{"url":"https://api.github.com/repos/owner/name/statuses/0","id":1,"state":"%s","description":null,"context":"%s"}' \
    "$2" "$1"
}
asked() {
  printf '%s' "$1" | "$before"
}
done_before=$(status prod-bot/deployed success)
bridge_only=$(status prod/deployed success)
gives true asked "[$bridge_only,$done_before]"
gives false asked "[$bridge_only]"
gives false asked "[$(status prod-bot/deployed failure),$(status prod-bot/deployed pending)]"
gives false asked '[]'
# One array for each page.
gives true asked "[$done_before]"$'\n'"[$bridge_only]"
gives true asked "[$bridge_only]"$'\n'"[$done_before]"
for input in '' '[{"context":' '{"message":"Not Found"}' '["prod-bot/deployed"]' "[]"$'\n''{}'; do
  refused "release-deployed-before: stdin is not a commit's statuses" asked "$input"
  [[ ! -s $work/stdout ]] || fail "a refusal wrote to stdout"
done

echo "release-test: passed"
