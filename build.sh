#!/bin/sh
set -eu

cd "$(dirname -- "$0")"

if ! command -v go >/dev/null 2>&1; then
    echo "[!] Go was not found. Install it from https://go.dev/dl/ and try again." >&2
    exit 1
fi

export CGO_ENABLED=0
GOOS=linux go build -trimpath -ldflags "-s -w" -o proxychain proxychain.go
echo "[+] Built proxychain (Linux)"
GOOS=windows go build -trimpath -ldflags "-s -w" -o proxychain.exe proxychain.go
echo "[+] Built proxychain.exe (Windows)"
