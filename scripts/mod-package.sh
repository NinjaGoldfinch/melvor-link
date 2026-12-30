#!/usr/bin/env bash
# Builds the mod and writes its release's two files, MelvorLink-<version>.zip and SHA256SUMS.
#
#   scripts/mod-package.sh <output directory> [tag]
#
# The version is <Version> in mod/Plugin/MelvorLink.csproj. With a tag it fails unless the tag is `mod-v` and
# that version. The output directory must be missing or empty. Every input is checked before anything is
# written, and a failure leaves no output. Needs the .NET 10 SDK and the game's reference DLLs, which
# Directory.Build.props finds.
set -euo pipefail
export LC_ALL=C

fail() {
  echo "mod-package: $1" >&2
  exit 1
}

[[ $# -eq 1 || $# -eq 2 ]] || fail "usage: mod-package.sh <output directory> [tag]"
output=$1
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
project=$root/mod/Plugin/MelvorLink.csproj
readme=$root/mod/Plugin/README.txt
license=$root/LICENSE

[[ -f $project ]] || fail "mod/Plugin/MelvorLink.csproj is missing"
versions=()
while IFS= read -r line || [[ -n $line ]]; do
  if [[ $line == *'<Version'[\ \>]* ]]; then
    versions+=("$line")
  fi
done < "$project"
number='(0|[1-9][0-9]*)'
[[ ${#versions[@]} -eq 1 \
  && ${versions[0]} =~ ^[[:space:]]*'<Version>'($number\.$number\.$number)'</Version>'[[:space:]]*$ ]] \
  || fail "mod/Plugin/MelvorLink.csproj does not have exactly one <Version> of the form 1.2.3"
version=${BASH_REMATCH[1]}
# `$#`, not the tag's length: an empty tag is a wrong one.
if [[ $# -eq 2 && $2 != "mod-v$version" ]]; then
  fail "the tag is not mod-v$version, the version in mod/Plugin/MelvorLink.csproj"
fi
[[ -n $output ]] || fail "the output directory is not named"
if [[ -e $output || -L $output ]]; then
  [[ -d $output ]] || fail "the output directory is not a directory"
  contents=$(ls -A -- "$output") || fail "the output directory cannot be read"
  [[ -z $contents ]] || fail "the output directory is not empty"
fi
# `cp` follows a link, which would put another file of this computer into a published zip.
[[ ! -L $readme && -f $readme ]] || fail "mod/Plugin/README.txt is not a regular file"
[[ ! -L $license && -f $license ]] || fail "LICENSE is not a regular file"
mapfile -t readme_lines < "$readme"
[[ ${#readme_lines[@]} -le 40 ]] || fail "mod/Plugin/README.txt has over 40 lines"

asset=MelvorLink-$version.zip
work=''
made_output=''
done_writing=''
cleanup() {
  if [[ -n $work ]]; then
    rm -rf -- "$work"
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

work=$(mktemp -d)
work=$(cd -- "$work" && pwd -P)

# As in the justfile.
export MSBUILDDISABLENODEREUSE=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

# In the root, so that global.json counts. --no-incremental: obj/ can hold a Core compiled with a debug path.
mkdir -- "$work/build"
(
  cd -- "$root"
  dotnet build "$project" -c Release -m:1 -p:UseSharedCompilation=false -p:DebugType=none \
    -p:GenerateDependencyFile=false -p:RestoreLockedMode=true -p:Version="$version" --no-incremental \
    -o "$work/build"
)

# Exactly the mod's two DLLs, so that one of the game, Godot or the loader can never be in a zip.
dlls=(MelvorLink.Core.dll MelvorLink.dll)
shopt -s nullglob dotglob
built=("$work/build"/*)
shopt -u nullglob dotglob
found="${built[*]##*/}"
[[ $found == "${dlls[*]}" ]] || fail "the build did not leave exactly ${dlls[*]}: $found"
for dll in "${dlls[@]}"; do
  [[ ! -L $work/build/$dll && -f $work/build/$dll ]] || fail "$dll is not a regular file"
done

# Standard input as hex, with nothing between the bytes.
hex() {
  od -An -v -tx1 | tr -d ' \n'
}

# A DLL must not hold where it was built. No `| grep -q`: with pipefail, an early match would end the pipe
# with SIGPIPE and read as not found.
for dll in "${dlls[@]}"; do
  bytes=$(hex < "$work/build/$dll")
  [[ -n $bytes ]] || fail "$dll cannot be read"
  for path in "$root" "$work"; do
    utf8=$(printf '%s' "$path" | hex)
    utf16=$(printf '%s' "$path" | iconv -f UTF-8 -t UTF-16LE | hex)
    [[ -n $utf8 && -n $utf16 ]] || fail "the build folder's path cannot be encoded"
    [[ $bytes != *"$utf8"* ]] || fail "$dll holds the path of the build folder, as UTF-8"
    [[ $bytes != *"$utf16"* ]] || fail "$dll holds the path of the build folder, as UTF-16"
  done
done

directory=$work/stage/mods/MelvorLink
mkdir -p -- "$directory"
for dll in "${dlls[@]}"; do
  cp -- "$work/build/$dll" "$directory/$dll"
done
cp -- "$readme" "$directory/README.txt"
cp -- "$license" "$directory/LICENSE.txt"
chmod 0755 "$work/stage" "$work/stage/mods" "$directory"
chmod 0644 "$directory"/*

# MSBuild's own tasks, so that no zip program is needed. The names are relative to this file's folder.
cat > "$work/pack.proj" <<'PROJECT'
<Project>
  <Target Name="Package">
    <ZipDirectory SourceDirectory="stage" DestinationFile="mod.zip" />
    <Unzip SourceFiles="mod.zip" DestinationFolder="unpacked" />
  </Target>
</Project>
PROJECT
(
  cd -- "$root"
  dotnet msbuild "$work/pack.proj" -m:1 -nologo -t:Package
)
diff -r -- "$work/stage" "$work/unpacked" || fail "the zip does not hold what was staged"
find "$work/unpacked" -type f -printf '%P\n' | sort

if [[ ! -d $output ]]; then
  mkdir -p -- "$output"
  made_output=yes
fi
cp -- "$work/mod.zip" "$output/$asset.partial"
mv -- "$output/$asset.partial" "$output/$asset"
(cd -- "$output" && sha256sum -- "$asset" > SHA256SUMS)
done_writing=yes
echo "mod-package: wrote $asset and SHA256SUMS"
