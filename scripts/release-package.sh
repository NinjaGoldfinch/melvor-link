#!/usr/bin/env bash
# Writes one program's two files, <program>-x86_64-linux.tar.gz and SHA256SUMS.
#
#   scripts/release-package.sh <program> <binary> <version> <commit> <built_at> <output directory>
#
# The program is melvor-bridge or melvor-bot. The version has no `v`, the commit is a full object id (40 hex
# characters with SHA-1, 64 with SHA-256) and built_at is like 2026-01-01T00:00:00Z. The output directory
# must be missing or empty. Every input is checked before anything is written.
set -euo pipefail
export LC_ALL=C

fail() {
  echo "release-package: $1" >&2
  exit 1
}

[[ $# -eq 6 ]] \
  || fail "usage: release-package.sh <program> <binary> <version> <commit> <built_at> <output directory>"
program=$1
binary=$2
version=$3
commit=$4
built_at=$5
output=$6

[[ $program == melvor-bridge || $program == melvor-bot ]] \
  || fail "the program is neither melvor-bridge nor melvor-bot"

[[ ! -L $binary && -f $binary && -x $binary ]] || fail "the binary is not a regular executable file"
[[ "v$version" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] \
  || fail "the version is not of the form 1.2.3 or 1.2.3-rc.1"
[[ $commit =~ ^([0-9a-f]{40}|[0-9a-f]{64})$ ]] \
  || fail "the commit is not 40 or 64 lower-case hex characters: $(printf '%q' "${commit:0:100}")"
[[ $built_at =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$ ]] \
  || fail "built_at is not like 2026-01-01T00:00:00Z"
mtime=$(date -u -d "$built_at" +%s 2>/dev/null) || fail "built_at is not a real time"
[[ -n $output ]] || fail "the output directory is not named"
if [[ -e $output || -L $output ]]; then
  [[ -d $output ]] || fail "the output directory is not a directory"
  contents=$(ls -A -- "$output") || fail "the output directory cannot be read"
  [[ -z $contents ]] || fail "the output directory is not empty"
fi

asset=$program-x86_64-linux.tar.gz
staging=''
made_output=''
done_writing=''
cleanup() {
  if [[ -n $staging ]]; then
    rm -rf -- "$staging"
  fi
  # A failure leaves nothing that a later step could upload.
  if [[ -z $done_writing ]]; then
    rm -f -- "$output/$asset.partial" "$output/$asset" "$output/SHA256SUMS"
    if [[ -n $made_output ]]; then
      rmdir -- "$output" 2>/dev/null || true
    fi
  fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

if [[ ! -d $output ]]; then
  mkdir -p -- "$output"
  made_output=yes
fi
staging=$(mktemp -d)

# The modes are set here and not left to the umask: the server unpacks as another user than the one that
# runs the program.
directory=$staging/$program
mkdir -- "$directory"
cp -- "$binary" "$directory/$program"
printf '{"version":"%s","commit":"%s","built_at":"%s"}\n' "$version" "$commit" "$built_at" \
  > "$directory/version.json"
chmod 0755 "$directory" "$directory/$program"
chmod 0644 "$directory/version.json"

tar --create --gzip --file="$output/$asset.partial" --directory="$staging" \
  --sort=name --owner=0 --group=0 --numeric-owner --mtime="@$mtime" "$program"
mv -- "$output/$asset.partial" "$output/$asset"
(cd -- "$output" && sha256sum -- "$asset" > SHA256SUMS)
done_writing=yes
echo "release-package: wrote $asset and SHA256SUMS"
