#!/usr/bin/env bash
# Build and run the LuaTools Linux client straight from this checkout.
#
#   ./run.sh                     # debug build, then launch
#   ./run.sh --no-build          # launch the existing build
#   ./run.sh luatools://add/730  # extra arguments go to the app
#
# For an installed copy with a menu entry, use installer.sh instead.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT="$ROOT/src/LuaToolsGui.Linux/LuaToolsGui.Linux.csproj"

CONFIGURATION="${CONFIGURATION:-Debug}"
BUILD=1
ARGS=()
for arg in "$@"; do
    case "$arg" in
        --no-build) BUILD=0 ;;
        --release) CONFIGURATION=Release ;;
        *) ARGS+=("$arg") ;;
    esac
done

find_dotnet() {
    local candidate
    for candidate in \
        "${DOTNET_ROOT:+$DOTNET_ROOT/dotnet}" \
        "$HOME/.dotnet/dotnet" \
        /usr/lib/dotnet/dotnet \
        /usr/share/dotnet/dotnet \
        "$(command -v dotnet 2>/dev/null)"; do
        [ -n "$candidate" ] && [ -x "$candidate" ] || continue
        if "$candidate" --list-sdks 2>/dev/null | grep -qE '^[0-9]+\.'; then
            echo "$candidate"
            return 0
        fi
    done
    return 1
}

install_dotnet() {
    local install_dir="${DOTNET_INSTALL_DIR:-$HOME/.dotnet}"
    local script

    echo "No .NET SDK found; installing one (8.0) into $install_dir …" >&2

    script="$(mktemp "${TMPDIR:-/tmp}/dotnet-install.XXXXXX")" || return 1

    if command -v curl >/dev/null 2>&1; then
        curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$script" || { rm -f "$script"; return 1; }
    elif command -v wget >/dev/null 2>&1; then
        wget -qO "$script" https://dot.net/v1/dotnet-install.sh || { rm -f "$script"; return 1; }
    else
        rm -f "$script"
        echo "curl or wget is required to download the .NET SDK automatically." >&2
        return 1
    fi

    if ! bash "$script" --channel 8.0 --install-dir "$install_dir"; then
        rm -f "$script"
        echo "Automatic .NET SDK installation failed." >&2
        return 1
    fi
    rm -f "$script"

    export DOTNET_ROOT="$install_dir"
    export PATH="$install_dir:$PATH"
}

DOTNET="$(find_dotnet || true)"
if [ -z "$DOTNET" ]; then
    install_dotnet || true
    DOTNET="$(find_dotnet || true)"
fi
if [ -z "$DOTNET" ]; then
    cat >&2 <<'EOF'
No .NET SDK found and the automatic install did not work. Install one (8.0 or newer) manually:

    curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0 --install-dir "$HOME/.dotnet"
    export DOTNET_ROOT="$HOME/.dotnet"
    export PATH="$HOME/.dotnet:$PATH"
EOF
    exit 1
fi
export DOTNET_ROOT="$(dirname "$DOTNET")"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

OUT="$ROOT/src/LuaToolsGui.Linux/bin/$CONFIGURATION/net8.0"
if [ "$BUILD" = 1 ]; then
    "$DOTNET" build "$PROJECT" -c "$CONFIGURATION" -v quiet --nologo
fi

# A publish with an explicit RID nests the output one level deeper; accept either layout.
BIN="$OUT/LuaTools"
[ -x "$BIN" ] || BIN="$OUT/linux-x64/LuaTools"

if [ ! -x "$BIN" ]; then
    echo "No build at $OUT — run without --no-build first." >&2
    exit 1
fi

exec "$BIN" "${ARGS[@]+"${ARGS[@]}"}"
