#!/bin/sh
# Downloads the Corfedo CLI from GitHub Releases. No .NET SDK is required.
set -eu

die() { printf 'corfedo: %s\n' "$*" >&2; exit 1; }
[ "$#" -eq 0 ] || die 'Configure installation with CORFEDO_VERSION, CORFEDO_INSTALL_DIR and CORFEDO_BIN_DIR.'
repository=https://github.com/corfedo/corfedo-cli
install_dir=${CORFEDO_INSTALL_DIR:-"$HOME/.local/share/corfedo/cli"}
bin_dir=${CORFEDO_BIN_DIR:-"$HOME/.local/bin"}
case "$install_dir" in /*) ;; *) die 'CORFEDO_INSTALL_DIR must be an absolute path.' ;; esac
case "$bin_dir" in /*) ;; *) die 'CORFEDO_BIN_DIR must be an absolute path.' ;; esac
newline='
'
case "$install_dir$bin_dir" in *"$newline"*) die 'Installation paths must not contain newlines.' ;; esac
for command in curl tar mktemp; do command -v "$command" >/dev/null || die "$command is required."; done

case "$(uname -s):$(uname -m)" in
    Darwin:arm64) rid=osx-arm64 ;;
    Linux:x86_64|Linux:amd64) rid=linux-x64 ;;
    *) die 'Supported targets are macOS arm64 and Linux x64.' ;;
esac
if command -v sha256sum >/dev/null; then
    digest() { sha256sum "$1" | awk '{print $1}'; }
elif command -v shasum >/dev/null; then
    digest() { shasum -a 256 "$1" | awk '{print $1}'; }
else
    die 'sha256sum or shasum is required.'
fi

version=${CORFEDO_VERSION:-}
if [ -z "$version" ]; then
    resolved=$(curl --connect-timeout 15 --max-time 180 -fsSLI --proto '=https' --proto-redir '=https' -o /dev/null -w '%{url_effective}' "$repository/releases/latest") \
        || die 'No release could be resolved. Set CORFEDO_VERSION to a published tag.'
    case "$resolved" in "$repository/releases/tag/"*) version=${resolved#"$repository/releases/tag/"} ;; *) die 'Could not resolve the latest release tag.' ;; esac
fi
case "$version" in v*) ;; *) version=v$version ;; esac
case "$version" in v|*[!a-zA-Z0-9._-]*) die 'Invalid release tag.' ;; esac

if [ -e "$bin_dir/corfedo" ] && [ ! -L "$bin_dir/corfedo" ]; then
    die "$bin_dir/corfedo already exists and is not an installer symlink."
fi
mkdir -p "$install_dir" "$bin_dir"
temporary=$(mktemp -d "$install_dir/.install.XXXXXXXX")
lock=$bin_dir/.corfedo-install.lock
lock_acquired=
link_temporary=$bin_dir/.corfedo-link.$(basename "$temporary")
cleanup() {
    rm -rf "$temporary"
    rm -f "$link_temporary"
    if [ -n "$lock_acquired" ]; then rmdir "$lock"; fi
}
trap cleanup 0
trap 'exit 1' HUP INT TERM
bundle=corfedo-$rid
archive=$bundle.tar.gz
url=$repository/releases/download/$version
printf 'Installing Corfedo %s (%s)...\n' "$version" "$rid"
curl --connect-timeout 15 --max-time 180 -fsSL --proto '=https' --proto-redir '=https' "$url/$archive" -o "$temporary/$archive" || die 'Archive download failed.'
curl --connect-timeout 15 --max-time 180 -fsSL --proto '=https' --proto-redir '=https' "$url/$archive.sha256" -o "$temporary/checksum" || die 'Checksum download failed.'
read -r expected filename < "$temporary/checksum" || die 'Invalid checksum file.'
case "$expected" in *[!a-fA-F0-9]*|'') die 'Invalid checksum.' ;; esac
[ "${#expected}" -eq 64 ] && [ "$filename" = "$archive" ] || die 'Invalid checksum file.'
[ "$(digest "$temporary/$archive")" = "$expected" ] || die 'Archive checksum mismatch; installation unchanged.'

tar -tzf "$temporary/$archive" > "$temporary/members" || die 'Invalid archive.'
while IFS= read -r member; do
    case "$member" in
        "$bundle/"|"$bundle/corfedo"|"$bundle/LICENSE"|"$bundle/NOTICE"|"$bundle/README.md"|"$bundle/contracts/"|"$bundle/contracts/LICENSE"|"$bundle/contracts/NOTICE") ;;
        *) die 'Unexpected archive contents.' ;;
    esac
done < "$temporary/members"
tar -tvzf "$temporary/$archive" | awk 'substr($0,1,1) != "-" && substr($0,1,1) != "d" {exit 1}' || die 'Archive links are not supported.'
tar -xzf "$temporary/$archive" -C "$temporary"
[ -f "$temporary/$bundle/corfedo" ] && [ ! -L "$temporary/$bundle/corfedo" ] || die 'Archive contains no CLI executable.'
chmod 755 "$temporary/$bundle/corfedo"
# Serialize publication for installers targeting the same command path.
attempt=0
until mkdir "$lock" 2>/dev/null; do
    attempt=$((attempt + 1))
    [ "$attempt" -lt 30 ] || die "Installation is busy. If no installer is running, remove $lock."
    sleep 1
done
lock_acquired=yes
[ ! -e "$bin_dir/corfedo" ] || [ -L "$bin_dir/corfedo" ] || die 'The command path is now an unmanaged binary.'
destination=$install_dir/$version-$rid
if [ -e "$destination" ] || [ -L "$destination" ]; then
    [ ! -L "$destination" ] && cmp -s "$temporary/$bundle/corfedo" "$destination/corfedo" \
        || die 'An installation with different contents already exists for this release tag.'
else
    mv "$temporary/$bundle" "$destination"
fi
printf '%s\n%s\n' "$install_dir" "$bin_dir" > "$temporary/.corfedo-install"
mv "$temporary/.corfedo-install" "$destination/.corfedo-install"
ln -s "$destination/corfedo" "$link_temporary"
mv -f "$link_temporary" "$bin_dir/corfedo"
printf 'Installed %s/corfedo\n' "$bin_dir"
case ":${PATH:-}:" in *":$bin_dir:"*) ;; *) printf 'Add %s to PATH to run corfedo.\n' "$bin_dir" ;; esac
