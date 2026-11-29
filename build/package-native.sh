#!/bin/sh
# Packages a NativeAOT publish directory using the installer's release asset names.
set -eu
[ "$#" -eq 3 ] || { echo 'Usage: package-native.sh RID PUBLISH_DIR OUTPUT_DIR' >&2; exit 1; }
rid=$1
case "$rid" in linux-x64|osx-arm64) ;; *) echo 'Unsupported RID' >&2; exit 1 ;; esac
publish=$2
output=$3
[ -x "$publish/corfedo" ] || { echo 'Missing native corfedo executable' >&2; exit 1; }
mkdir -p "$output"
temporary=$(mktemp -d)
trap 'rm -rf "$temporary"' 0
trap 'exit 1' HUP INT TERM
bundle=corfedo-$rid
mkdir -p "$temporary/$bundle/contracts"
for file in corfedo LICENSE NOTICE README.md; do cp "$publish/$file" "$temporary/$bundle/$file"; done
for file in LICENSE NOTICE; do cp "$publish/contracts/$file" "$temporary/$bundle/contracts/$file"; done
archive=$bundle.tar.gz
COPYFILE_DISABLE=1 tar -czf "$output/$archive" -C "$temporary" "$bundle"
if command -v sha256sum >/dev/null; then
    hash=$(sha256sum "$output/$archive" | awk '{print $1}')
else
    hash=$(shasum -a 256 "$output/$archive" | awk '{print $1}')
fi
printf '%s  %s\n' "$hash" "$archive" > "$output/$archive.sha256"
printf '%s\n' "$output/$archive"
