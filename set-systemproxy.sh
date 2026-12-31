#!/bin/sh
set -eu

here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
backup="$here/proxy-backup.txt"
base=org.gnome.system.proxy

usage() {
    cat <<EOF
usage: $0 enable [HOST:PORT]    save the GNOME proxy settings, then use proxychain
       $0 disable               restore the saved settings
       $0 status                show the current settings
       $0 env [HOST:PORT]       print shell variables for programs that ignore GNOME

HOST:PORT defaults to 127.0.0.1:8081
EOF
}

die() {
    echo "[!] $*" >&2
    exit 1
}

parse_server() {
    server=${1:-127.0.0.1:8081}
    host=${server%:*}
    port=${server##*:}
    case $server in *:*) ;; *) die "expected HOST:PORT, got '$server'" ;; esac
    case $host in ''|*[!A-Za-z0-9.-]*) die "invalid host '$host'" ;; esac
    case $port in ''|*[!0-9]*|??????*) die "invalid port '$port'" ;; esac
    if [ "$port" -lt 1 ] || [ "$port" -gt 65535 ]; then
        die "invalid port '$port'"
    fi
}

need_gnome() {
    command -v gsettings >/dev/null 2>&1 &&
        gsettings get "$base" mode >/dev/null 2>&1 ||
        die "GNOME proxy settings not found. Use: eval \"\$($0 env)\""
}

keys() {
    cat <<EOF
$base.http host
$base.http port
$base.https host
$base.https port
$base mode
EOF
}

show() {
    keys | while read -r schema key; do
        echo "  $schema $key = $(gsettings get "$schema" "$key")"
    done
    if [ -f "$backup" ]; then
        echo "  snapshot: $backup"
    else
        echo "  snapshot: none"
    fi
}

enable() {
    parse_server "${1:-}"
    need_gnome
    if [ -f "$backup" ]; then
        echo "[i] Existing snapshot kept: $backup"
    else
        keys | while read -r schema key; do
            value=$(gsettings get "$schema" "$key") || exit 1
            echo "$schema $key $value"
        done > "$backup.tmp" || { rm -f "$backup.tmp"; die "could not read the current settings"; }
        mv "$backup.tmp" "$backup"
        echo "[+] Saved current proxy settings to $backup"
    fi
    for proto in http https; do
        gsettings set "$base.$proto" host "$host"
        gsettings set "$base.$proto" port "$port"
    done
    gsettings set "$base" mode manual
    echo "[+] GNOME proxy set to $server"
    show
}

disable() {
    need_gnome
    if [ -f "$backup" ]; then
        while read -r schema key value; do
            gsettings set "$schema" "$key" "$value"
        done < "$backup"
        rm -f "$backup"
        echo "[+] Restored the saved proxy settings"
    else
        gsettings set "$base" mode none
        echo "[i] No snapshot found, so the proxy was turned off"
    fi
    show
}

print_env() {
    parse_server "${1:-}"
    for name in http_proxy https_proxy HTTP_PROXY HTTPS_PROXY; do
        echo "export $name=http://$server"
    done
}

case ${1:-} in
    enable)  enable "${2:-}" ;;
    disable) disable ;;
    status)  need_gnome; show ;;
    env)     print_env "${2:-}" ;;
    -h|--help) usage ;;
    *)       usage >&2; exit 2 ;;
esac
