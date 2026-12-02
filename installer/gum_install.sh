#!/usr/bin/env bash

# gum is required for the UI
if ! command -v gum >/dev/null 2>&1; then
    echo "This installer needs gum (https://github.com/charmbracelet/gum)."
    echo "Install it with e.g. 'brew install gum' or see the gum README, then re-run."
    exit 1
fi

info ()    { gum style --foreground 212 "• $*"; }
success () { gum style --foreground 42 --bold "✓ $*"; }
fail ()    { gum style --foreground 196 --bold "✗ $*" >&2; exit 1; }

# Work in a temp directory so nothing lands in (or collides with) the current directory
tmp=$(mktemp -d)

__cleanup ()
{
    rm -rf "$tmp"
}

trap __cleanup EXIT

gum style --border rounded --border-foreground 212 --padding "0 2" --margin "1 0" \
    "$(gum style --bold 'ArchLens installer')"

OS=$(uname -s)
ARCH=$(uname -m)

# Map the OS and architecture to the release asset names
case "$OS" in
    Linux)  os="linux" ;;
    Darwin) os="darwin" ;;
    *) fail "Unsupported OS: $OS (Windows users: download the zip from the releases page)" ;;
esac

case "$ARCH" in
    x86_64|amd64)  arch="amd64" ;;
    arm64|aarch64) arch="arm64" ;;
    *) fail "Unsupported architecture: $ARCH" ;;
esac

URL="https://github.com/archlens/ArchLensGo/releases/latest/download/archlens-${os}-${arch}.tar.gz"

# Download and extract
info "Detected ${os}/${arch}"

gum spin --spinner dot --show-error --title "Downloading $URL" -- \
    curl --proto "=https" -fsSL -o "$tmp/archlens.tar.gz" "$URL" \
    || fail "Failed to download $URL"

gum spin --spinner dot --show-error --title "Extracting archive" -- \
    tar -xzf "$tmp/archlens.tar.gz" -C "$tmp" \
    || fail "Failed to extract the archive"

# The binary may sit at the archive root or in a folder, so locate it
bin=$(find "$tmp" -type f -name archlens | head -n1)
[[ -z "$bin" ]] && fail "Could not find the archlens binary in the archive"

chmod +x "$bin"
gum spin --spinner dot --title "Verifying binary" -- "$bin" --help \
    || fail "The downloaded binary failed to run"

# Choose where to install it
target="/usr/local/bin/archlens"
input=""
if { : </dev/tty; } 2>/dev/null; then
    input=$(gum input \
        --prompt "Install path › " \
        --placeholder "$target" \
        --width 60 \
        </dev/tty) || fail "Cancelled"
fi
target=${input:-$target}

# A directory means "put archlens in there"
if [[ -d "$target" ]]; then
    target="${target%/}/archlens"
fi

dir=$(dirname "$target")
[[ -d "$dir" ]] || fail "Directory does not exist: $dir"

# Only ask for sudo when the destination isn't writable.
# sudo runs outside gum spin so its password prompt stays visible.
if [[ -w "$dir" ]]; then
    install -m 0755 "$bin" "$target" \
        || fail "Failed to move the binary to $target"
else
    info "$dir is not writable, using sudo"
    sudo install -m 0755 "$bin" "$target" \
        || fail "Failed to move the binary to $target"
fi

success "Binary moved to $target successfully"
