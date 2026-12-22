#!/usr/bin/env bash
set -euo pipefail

# Certbot deploy hook for native Miningcore Stratum TLS.
# Secrets are read from protected files and are never passed on the command line.
DOMAIN="${RENEWED_DOMAINS%% *}"
EXPECTED_DOMAIN="eu.go-poolmining.com"
CONFIG="/etc/miningcore/config.json"
PFX="/etc/miningcore/tls/stratum.pfx"
PASSWORD_FILE="/etc/miningcore/tls/stratum-pfx.pass"
BINARY="/opt/miningcore/Miningcore"

if [[ "$DOMAIN" != "$EXPECTED_DOMAIN" ]]; then
    exit 0
fi

umask 077
tmp="$(mktemp /etc/miningcore/tls/.stratum.pfx.XXXXXX)"
previous="${PFX}.previous"
cleanup() { rm -f "$tmp"; }
trap cleanup EXIT

openssl pkcs12 -export \
    -inkey "$RENEWED_LINEAGE/privkey.pem" \
    -in "$RENEWED_LINEAGE/cert.pem" \
    -certfile "$RENEWED_LINEAGE/chain.pem" \
    -name "$EXPECTED_DOMAIN" \
    -passout "file:$PASSWORD_FILE" \
    -out "$tmp"
openssl pkcs12 -in "$tmp" -passin "file:$PASSWORD_FILE" -noout -info >/dev/null 2>&1

if [[ -f "$PFX" ]]; then
    install -o root -g miningcore -m 0640 "$PFX" "$previous"
fi
install -o root -g miningcore -m 0640 "$tmp" "$PFX"

if ! sudo -u miningcore "$BINARY" -c "$CONFIG" -dc >/dev/null; then
    if [[ -f "$previous" ]]; then
        install -o root -g miningcore -m 0640 "$previous" "$PFX"
    fi
    exit 1
fi

if ! systemctl restart miningcore; then
    if [[ -f "$previous" ]]; then
        install -o root -g miningcore -m 0640 "$previous" "$PFX"
        systemctl restart miningcore
    fi
    exit 1
fi

for _ in {1..30}; do
    if curl -fsS http://127.0.0.1:4000/api/health-check >/dev/null; then
        break
    fi
    sleep 1
done
curl -fsS http://127.0.0.1:4000/api/health-check >/dev/null

mapfile -t tls_ports < <(jq -r '.pools[] | select(.enabled == true) | .ports | to_entries[] | select(.value.tls == true) | .key' "$CONFIG")
for port in "${tls_ports[@]}"; do
    openssl s_client -connect "127.0.0.1:$port" -servername "$EXPECTED_DOMAIN" \
        -verify_hostname "$EXPECTED_DOMAIN" -verify_return_error -tls1_2 </dev/null 2>/dev/null |
        grep -q 'Verify return code: 0 (ok)'
done

rm -f "$previous"
