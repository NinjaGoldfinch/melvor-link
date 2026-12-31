#!/usr/bin/env bash
# Tries what the mod's two release scripts must accept and refuse.
#
#   scripts/mod-release-test.sh         needs bash only; `just check` runs it
#   scripts/mod-release-test.sh paths   builds twice: mod-package.sh must find the build folder's path in a DLL
set -euo pipefail
export LC_ALL=C

fail() {
  echo "mod-release-test: $1" >&2
  exit 1
}

[[ $# -eq 0 || ($# -eq 1 && $1 == paths) ]] || fail "usage: mod-release-test.sh [paths]"
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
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

# A copy of what mod-package.sh reads, with one more Core source file from stdin. Its build must be refused.
leaks() {
  local form=$1 copy=$work/$1
  mkdir -- "$copy"
  tar --create --directory="$root" --exclude=obj --exclude=bin \
    scripts mod Directory.Build.props global.json LICENSE | tar --extract --directory="$copy"
  cat > "$copy/mod/Core/PathLeak.cs"
  refused "mod-package: MelvorLink.Core.dll holds the path of the build folder, as $form" \
    "$copy/scripts/mod-package.sh" "$copy/out"
  [[ ! -e $copy/out ]] || fail "a refused package left files"
}

if [[ $# -eq 1 ]]; then
  leaks UTF-16 <<'SOURCE'
using System.Runtime.CompilerServices;

namespace MelvorLink.Core;

public static class PathLeak
{
    public static string Use() => Here();

    static string Here([CallerFilePath] string path = "") => path;
}
SOURCE
  leaks UTF-8 <<'SOURCE'
using System.Runtime.CompilerServices;

namespace MelvorLink.Core;

[System.AttributeUsage(System.AttributeTargets.Class)]
public sealed class PathMarkAttribute([CallerFilePath] string path = "") : System.Attribute
{
    public string Path { get; } = path;
}

[PathMark]
public static class PathLeak;
SOURCE
  echo "mod-release-test: a path in a DLL is found"
  exit 0
fi

package=$root/scripts/mod-package.sh
section=$root/scripts/changelog-section.sh

[[ $(< "$root/mod/Plugin/MelvorLink.csproj") =~ '<Version>'([0-9.]+)'</Version>' ]] \
  || fail "the mod's version cannot be read"
version=${BASH_REMATCH[1]}

wrong_tag="mod-package: the tag is not mod-v$version, the version in mod/Plugin/MelvorLink.csproj"
for tag in mod-v0.0.0 '' "v$version"; do
  refused "$wrong_tag" "$package" "$work/out" "$tag"
  [[ ! -e $work/out ]] || fail "a refused package left files"
done
mkdir -- "$work/full"
touch -- "$work/full/file"
refused "mod-package: the output directory is not empty" "$package" "$work/full"
[[ $(ls -A -- "$work/full") == file ]] || fail "a refused package changed the directory"

# The mod's own changelog has notes for its version. Without the lines under `## Unreleased`: those are
# normal between two releases, and only a tag refuses them.
unreleased=''
while IFS= read -r line || [[ -n $line ]]; do
  if [[ $line == '## '* ]]; then
    unreleased=''
    [[ $line != '## Unreleased' ]] || unreleased=yes
  elif [[ -n $unreleased ]]; then
    continue
  fi
  printf '%s\n' "$line"
done < "$root/mod/CHANGELOG.md" > "$work/own.md"
"$section" "$work/own.md" "$version" > /dev/null || fail "mod/CHANGELOG.md has no good notes for $version"

entries=$'- One change.\n- Another.'
good=$'# Changelog\n\n## Unreleased\n\n## 1.2.3\n\n'$entries$'\n\n## 1.2.2\n\n- Older.'

# Writes the good changelog with one change: the first $1 becomes $2.
changed() {
  local text=${good/"$1"/$2}
  [[ $text != "$good" ]] || fail "the change to the changelog changed nothing: $1"
  printf '%s\n' "$text" > "$work/changed.md"
}

# Fails unless the file gives exactly these lines for 1.2.3.
prints() {
  "$section" "$1" 1.2.3 > "$work/stdout" || fail "refused a good changelog"
  printf '%s\n' "$2" | cmp -s - "$work/stdout" || fail "did not print the section exactly"
}

# Fails unless the changed changelog is refused with this message and nothing on stdout.
rejects() {
  refused "changelog-section: $1" "$section" "$work/changed.md" 1.2.3
  [[ ! -s $work/stdout ]] || fail "a refusal wrote to stdout: $1"
}

printf '%s\n' "$good" > "$work/good.md"
prints "$work/good.md" "$entries"

changed '## 1.2.3' '## 1.2.4'
rejects "there is no section for 1.2.3"
changed "$entries" ''
rejects "the section for 1.2.3 is empty"
changed '- Older.' $'- Older.\n\n## 1.2.3\n\n- Again.'
rejects "there are two or more sections for 1.2.3"
changed '## Unreleased' $'## Unreleased\n\n- Not yet.'
rejects "'## Unreleased' still holds lines"
heading="a heading is neither '## Unreleased' nor like '## 1.2.3': "
changed '## Unreleased' '## unreleased'
rejects "$heading$(printf '%q' '## unreleased')"
changed '## 1.2.2' '## v0.2.0'
rejects "$heading$(printf '%q' '## v0.2.0')"

# 3,500 characters pass and 3,501 do not, and they are characters and not bytes.
printf -v long '%3498s' ''
for letter in x é; do
  text="- ${long// /$letter}"
  changed "$entries" "$text"
  prints "$work/changed.md" "$text"
  changed "$entries" "$text$letter"
  rejects "the section for 1.2.3 is over 3,500 characters"
done

# With --or-none a missing section is no failure, and nothing else gets through with it.
"$section" "$work/good.md" 1.2.3 --or-none > "$work/stdout" || fail "--or-none refused a good changelog"
printf '%s\n' "$entries" | cmp -s - "$work/stdout" || fail "--or-none did not print the section exactly"
"$section" "$work/good.md" 9.9.9 --or-none > "$work/stdout" || fail "--or-none refused a missing section"
[[ ! -s $work/stdout ]] || fail "--or-none printed something for a missing section"
changed '## Unreleased' $'## Unreleased\n\n- Not yet.'
refused "changelog-section: '## Unreleased' still holds lines" "$section" "$work/changed.md" 9.9.9 --or-none
changed '## 1.2.2' '## v0.2.0'
refused "changelog-section: $heading$(printf '%q' '## v0.2.0')" "$section" "$work/changed.md" 9.9.9 --or-none
changed "$entries" ''
refused "changelog-section: the section for 1.2.3 is empty" "$section" "$work/changed.md" 1.2.3 --or-none
refused "changelog-section: usage: changelog-section.sh <file> <version> [--or-none]" \
  "$section" "$work/good.md" 1.2.3 --or-nothing

echo "mod-release-test: passed"
