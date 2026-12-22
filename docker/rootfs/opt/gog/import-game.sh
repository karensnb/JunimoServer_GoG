#!/bin/bash
# Copies the Linux GOG game into the server folder. Accepts the installer or an installed copy.
# Usage: import-game.sh <source> <destination> [--no-content]
set -euo pipefail

src="${1%/}"
dest="${2%/}"
no_content=false
[ "${3:-}" = "--no-content" ] && no_content=true

STAMP="${dest}/.gog-import"
# The mod needs these files.
REQUIRED_FILES=("Stardew Valley.dll" "StardewValley" "GalaxyCSharp.dll" "Lidgren.Network.dll")
# The game needs these files to connect to GOG.
GALAXY_LIBS=("libGalaxy64.so" "libGalaxyCSharpGlue.so")

tmp=""
cleanup() { [ -z "${tmp}" ] || rm -rf "${tmp}"; }
trap cleanup EXIT

fail() {
    echo "[gog-import] ERROR: $1" >&2
    exit 1
}

find_game_root() {
    local dir
    for dir in "$1" "$1/game" "$1/data/noarch/game"; do
        if [ -f "${dir}/Stardew Valley.dll" ]; then
            echo "${dir}"
            return 0
        fi
    done
    return 1
}

fingerprint() { stat -c '%n|%s|%Y' "$1"; }

[ -d "${src}" ] || fail "${src} does not exist. Mount the folder that holds your GOG copy of the game there."

installer=""
if root="$(find_game_root "${src}")"; then
    want="$(fingerprint "${root}/Stardew Valley.dll")"
else
    shopt -s nullglob nocaseglob
    installers=("${src}"/stardew_valley*.sh)
    shopt -u nullglob nocaseglob
    if [ "${#installers[@]}" -eq 0 ]; then
        if [ -n "$(find "${src}" -maxdepth 1 -iname '*.exe' -print -quit)" ]; then
            fail "${src} holds the Windows version. Download the Linux installer of Stardew Valley from your GOG library instead."
        fi
        fail "no game found in ${src}. Put the Linux GOG installer (stardew_valley_*.sh) or an installed Linux copy there."
    fi
    [ "${#installers[@]}" -eq 1 ] || fail "${src} holds more than one installer, keep only one: ${installers[*]}"
    installer="${installers[0]}"
    want="$(fingerprint "${installer}")"
fi

if [ "$(cat "${STAMP}" 2>/dev/null || true)" = "${want}" ]; then
    echo "[gog-import] Game files are up to date, skipping."
    exit 0
fi

mkdir -p "${dest}"
rm -rf "${dest}"/.gog-extract.*
rm -f "${STAMP}"

if [ -n "${installer}" ]; then
    echo "[gog-import] Extracting $(basename "${installer}")..."
    tmp="$(mktemp -d "${dest}/.gog-extract.XXXXXX")"
    # unzip returns 1 for a harmless warning here. Above 1 is a real error.
    rc=0
    unzip -q "${installer}" 'data/noarch/game/*' -d "${tmp}" || rc=$?
    [ "${rc}" -le 1 ] || fail "could not extract ${installer} (unzip exit code ${rc}). The download may be incomplete."
    root="$(find_game_root "${tmp}")" || fail "${installer} does not contain Stardew Valley."
fi

for file in "${REQUIRED_FILES[@]}"; do
    [ -f "${root}/${file}" ] || fail "'${file}' is missing from the game folder. The server needs a complete Linux GOG copy of Stardew Valley 1.6."
done
# This file only exists in the Steam version.
if [ -f "${root}/Steamworks.NET.dll" ]; then
    fail "${src} holds the Steam version of Stardew Valley. Use the Linux installer from your GOG library instead."
fi
for lib in "${GALAXY_LIBS[@]}"; do
    [ -f "${root}/${lib}" ] || fail "'${lib}' is missing from the game folder. Without it the server cannot sign in to GOG and has no invite code. Use a complete Linux GOG copy, for example the installer from your GOG library."
done

# Skip mods and SMAPI, because the server has its own.
excludes=(--exclude=./Mods --exclude=./smapi-internal '--exclude=./StardewModdingAPI*')
if [ "${no_content}" = true ]; then
    excludes+=(--exclude=./Content)
fi

echo "[gog-import] Copying game files to ${dest}..."
tar -C "${root}" "${excludes[@]}" -cf - . | tar -C "${dest}" --no-same-owner -xf -

# Restore the original launcher if SMAPI replaced it.
if [ -f "${dest}/StardewValley-original" ]; then
    mv -f "${dest}/StardewValley-original" "${dest}/StardewValley"
fi
chmod +x "${dest}/StardewValley"
# Make SMAPI install again.
rm -f "${dest}/smapi-internal/.sdvd-smapi-build"

for lib in "${GALAXY_LIBS[@]}"; do
    perl "$(dirname "$0")/clear-execstack.pl" "${dest}/${lib}"
done

echo "${want}" > "${STAMP}"
echo "[gog-import] Game files ready."
