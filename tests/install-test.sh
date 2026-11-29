#!/bin/sh
# Exercises installation with real packaged bytes and a local GitHub-download fixture.
set -eu
[ "$#" -ge 2 ] && [ "$#" -le 3 ] || { echo 'Usage: install-test.sh RID ASSET_DIR [NATIVE_SMOKE]' >&2; exit 1; }
rid=$1
assets=$2
root=$(CDPATH= cd "$(dirname "$0")/.." && pwd)
temporary=$(mktemp -d)
trap 'rm -rf "$temporary"' 0
trap 'exit 1' HUP INT TERM
mkdir -p "$temporary/tools" "$temporary/home"
cat > "$temporary/tools/curl" <<'CURL'
#!/bin/sh
set -eu
output=
url=
while [ "$#" -gt 0 ]; do
    case "$1" in
        -o) output=$2; shift 2 ;;
        --proto|--proto-redir|--connect-timeout|--max-time|-w) shift 2 ;;
        https://*) url=$1; shift ;;
        -*) shift ;;
        *) exit 1 ;;
    esac
done
case "$url" in
    https://github.com/corfedo/corfedo-cli/releases/latest)
        printf 'https://github.com/corfedo/corfedo-cli/releases/tag/v0.1.0-test'; exit 0 ;;
    https://github.com/corfedo/corfedo-cli/releases/download/*/corfedo-*) ;;
    *) exit 1 ;;
esac
asset=${url##*/}
if [ "${CORFEDO_TEST_BAD_CHECKSUM:-0}" = 1 ] && [ "$asset" = "corfedo-$CORFEDO_TEST_RID.tar.gz.sha256" ]; then
    printf '%064d  %s\n' 0 "corfedo-$CORFEDO_TEST_RID.tar.gz" > "$output"
else
    cp "$CORFEDO_TEST_ASSETS/$asset" "$output"
fi
CURL
chmod +x "$temporary/tools/curl"
export PATH="$temporary/tools:$PATH"
export HOME="$temporary/home"
export CORFEDO_INSTALL_DIR="$temporary/install space"
export CORFEDO_BIN_DIR="$temporary/bin space"
export CORFEDO_TEST_ASSETS="$assets" CORFEDO_TEST_RID="$rid"
export CORFEDO_VERSION=0.1.0-test
sh "$root/install.sh"
[ -L "$CORFEDO_BIN_DIR/corfedo" ]
"$CORFEDO_BIN_DIR/corfedo" version --format json > "$temporary/version.json"
grep -q '"command":"version"' "$temporary/version.json"
target=$(readlink "$CORFEDO_BIN_DIR/corfedo")
[ -f "$(dirname "$target")/LICENSE" ]
echo 'Pinned installation runs corfedo and preserves package notices.'

unset CORFEDO_VERSION
sh "$root/install.sh"
[ "$(readlink "$CORFEDO_BIN_DIR/corfedo")" = "$target" ]
echo 'Latest release resolution and repeated installation passed.'

export CORFEDO_VERSION=v0.1.0-next CORFEDO_TEST_BAD_CHECKSUM=1
if sh "$root/install.sh" > "$temporary/failure.log" 2>&1; then echo 'Corrupt upgrade was accepted' >&2; exit 1; fi
grep -q 'checksum mismatch' "$temporary/failure.log"
[ "$(readlink "$CORFEDO_BIN_DIR/corfedo")" = "$target" ]
"$CORFEDO_BIN_DIR/corfedo" version --format json > /dev/null
unset CORFEDO_TEST_BAD_CHECKSUM
echo 'Checksum failure preserves the working installation.'

original_bin=$CORFEDO_BIN_DIR
export CORFEDO_BIN_DIR="$temporary/consumer-bin"
mkdir -p "$CORFEDO_BIN_DIR"
printf 'consumer file\n' > "$CORFEDO_BIN_DIR/corfedo"
if sh "$root/install.sh" > "$temporary/failure.log" 2>&1; then echo 'Consumer binary was overwritten' >&2; exit 1; fi
[ "$(cat "$CORFEDO_BIN_DIR/corfedo")" = 'consumer file' ]
export CORFEDO_BIN_DIR="$original_bin"
echo 'An existing consumer binary is preserved.'

mkdir -p "$temporary/bad-assets" "$temporary/unexpected"
printf 'unexpected\n' > "$temporary/unexpected/extra"
COPYFILE_DISABLE=1 tar -czf "$temporary/bad-assets/corfedo-$rid.tar.gz" -C "$temporary/unexpected" extra
if command -v sha256sum >/dev/null; then
    hash=$(sha256sum "$temporary/bad-assets/corfedo-$rid.tar.gz" | awk '{print $1}')
else
    hash=$(shasum -a 256 "$temporary/bad-assets/corfedo-$rid.tar.gz" | awk '{print $1}')
fi
printf '%s  corfedo-%s.tar.gz\n' "$hash" "$rid" > "$temporary/bad-assets/corfedo-$rid.tar.gz.sha256"
export CORFEDO_TEST_ASSETS="$temporary/bad-assets"
if sh "$root/install.sh" > "$temporary/failure.log" 2>&1; then echo 'Unexpected archive was accepted' >&2; exit 1; fi
grep -q 'Unexpected archive contents' "$temporary/failure.log"
[ "$(readlink "$CORFEDO_BIN_DIR/corfedo")" = "$target" ]
echo 'Unexpected archive contents cannot replace the working installation.'

if [ "$#" -eq 3 ]; then
    export CORFEDO_TEST_ASSETS="$assets"
    "$3" --update-install "$CORFEDO_BIN_DIR/corfedo" 0.1.0-next
    updated=$(readlink "$CORFEDO_BIN_DIR/corfedo")
    [ "$updated" != "$target" ]
    case "$updated" in */v0.1.0-next-"$rid"/corfedo) ;; *) echo 'Update selected the wrong bundle' >&2; exit 1 ;; esac
    "$CORFEDO_BIN_DIR/corfedo" version --format json > /dev/null
    echo 'Native updater preserves custom installation paths and activates the requested release.'
fi

# Two installers publish the same immutable bundle without nested directories or missing command links.
export CORFEDO_VERSION=v0.1.0-concurrent
sh "$root/install.sh" > "$temporary/concurrent-1.log" &
first=$!
sh "$root/install.sh" > "$temporary/concurrent-2.log" &
second=$!
wait "$first"
wait "$second"
"$CORFEDO_BIN_DIR/corfedo" version > /dev/null
[ ! -d "$CORFEDO_INSTALL_DIR/v0.1.0-concurrent-$rid/corfedo-$rid" ]
[ ! -d "$CORFEDO_BIN_DIR/.corfedo-install.lock" ]
echo 'Concurrent installers publish one runnable bundle.'

# Interrupt after creating the replacement link, before the atomic command-path switch.
prior=$(readlink "$CORFEDO_BIN_DIR/corfedo")
cat > "$temporary/tools/ln" <<'LINK'
#!/bin/sh
/bin/ln "$@"
kill -TERM "$PPID"
sleep 1
LINK
chmod +x "$temporary/tools/ln"
export CORFEDO_VERSION=v0.1.0-interrupted
if sh "$root/install.sh" > "$temporary/interrupted.log" 2>&1; then echo 'Interruption was not observed' >&2; exit 1; fi
rm "$temporary/tools/ln"
[ "$(readlink "$CORFEDO_BIN_DIR/corfedo")" = "$prior" ]
[ ! -d "$CORFEDO_BIN_DIR/.corfedo-install.lock" ]
"$CORFEDO_BIN_DIR/corfedo" version > /dev/null
echo 'Interrupted activation preserves the current command.'
