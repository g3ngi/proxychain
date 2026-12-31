#!/bin/sh
set -eu

here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
src="$here/proxychain.py"
out="$here/proxychain"

if ! python3 -c 'import sys; sys.exit(sys.version_info < (3, 8))' 2>/dev/null; then
    echo "[!] Python 3.8 or newer is required (python3 not found or too old)." >&2
    exit 1
fi

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

cp "$src" "$tmp/__main__.py"
python3 -m zipapp "$tmp" -p "/usr/bin/env python3" -o "$out"
chmod +x "$out"

echo "[+] Built $out"
echo "    Run it with:  ./proxychain both"
