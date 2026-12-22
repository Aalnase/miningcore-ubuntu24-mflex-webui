#!/usr/bin/env bash
set -euo pipefail

BACKUP=${BACKUP:-/var/backups/go-poolmining/dgb-four-port-20260805T021745Z}
RELEASE=${RELEASE:-/opt/miningcore-releases/dgb-four-port-20260805T030028Z}
CANDIDATE=${CANDIDATE:-/etc/miningcore/candidates/dgb-four-port-20260805T030028Z.json}
WEB_CANDIDATE=${WEB_CANDIDATE:-/var/lib/aalnase-pool-installer/dgb-four-port-20260805T030028Z-index.html}
NGINX_CANDIDATE=${NGINX_CANDIDATE:-/etc/nginx/nginx.conf.dgb-four-port-20260805T030028Z}
HOOK_CANDIDATE=${HOOK_CANDIDATE:-/etc/miningcore/candidates/miningcore-stratum-certbot-deploy-hook.sh}
ROLLBACK="$BACKUP/rollback.sh"
DOMAIN=eu.go-poolmining.com
PORTS=(4132 4133 4134 4135)
activated=0

tls_protocols() {
    grep -E '^\s*ssl_protocols' "$1" | cut -d'#' -f1 | xargs
}

rollback_and_exit() {
    rc=${1:-1}
    trap - ERR INT TERM
    if (( activated )); then
        echo "Activation failed; executing validated rollback" >&2
        if ! "$ROLLBACK" "$BACKUP"; then
            echo "CRITICAL: activation and rollback both failed" >&2
            exit 125
        fi
    fi
    exit "$rc"
}
trap 'rollback_and_exit $?' ERR
trap 'rollback_and_exit 130' INT
trap 'rollback_and_exit 143' TERM

# Fail-closed preflight: no active file is changed before every check succeeds.
systemctl is-active --quiet miningcore
systemctl is-active --quiet nginx
[[ -x "$RELEASE/Miningcore" && -r "$CANDIDATE" && -r "$WEB_CANDIDATE" ]]
[[ -x "$ROLLBACK" && -x "$HOOK_CANDIDATE" && -r "$NGINX_CANDIDATE" ]]
cmp -s /etc/miningcore/config.json "$BACKUP/config.json"
[[ $(readlink -f /opt/miningcore) == $(<"$BACKUP/active-release-path.txt") ]]
jq empty "$CANDIDATE"
jq -e '
  (.pools[] | select(.id=="digibyte")) as $p |
  $p.miningProfile.enabled==true and
  $p.miningProfile.algorithm=="SHA256D" and
  $p.miningProfile.difficultyFactor==2428 and
  $p.miningProfile.expectedSharesPerSecond==0.0959 and
  $p.miningProfile.shareInterval==10.43 and
  $p.miningProfile.highEndThreshold==50 and
  (($p.ports|keys|map(tonumber)|sort)==[4132,4133,4134,4135]) and
  $p.ports["4132"].difficulty==2428 and $p.ports["4132"].varDiff.minDiff==16 and
  $p.ports["4133"].difficulty==2428 and $p.ports["4133"].varDiff.minDiff==16 and $p.ports["4133"].tls==true and
  $p.ports["4134"].difficulty==242800 and $p.ports["4134"].varDiff.minDiff==121400 and
  $p.ports["4135"].difficulty==242800 and $p.ports["4135"].varDiff.minDiff==121400 and $p.ports["4135"].tls==true and
  (["4132","4133","4134","4135"] | all(. as $k | $p.ports[$k].varDiff.targetTime==10.43 and $p.ports[$k].varDiff.retargetTime==90 and $p.ports[$k].varDiff.variancePercent==15 and ($p.ports[$k].varDiff.maxDelta==null) and ($p.ports[$k].varDiff.maxDiff==null)))
' "$CANDIDATE" >/dev/null
sudo -u miningcore "$RELEASE/Miningcore" -c "$CANDIDATE" -dc >/dev/null
bash -n "$HOOK_CANDIDATE"
bash -n "$ROLLBACK"
nginx -t -c "$NGINX_CANDIDATE"
[[ $(tls_protocols "$NGINX_CANDIDATE") == 'ssl_protocols TLSv1.2 TLSv1.3;' ]]
openssl x509 -in /etc/letsencrypt/live/$DOMAIN/cert.pem -noout -checkend 604800 >/dev/null
openssl pkcs12 -in /etc/miningcore/tls/stratum.pfx -passin file:/etc/miningcore/tls/stratum-pfx.pass -noout >/dev/null
[[ $(stat -c %U:%G /etc/miningcore/tls/stratum.pfx) == root:miningcore ]]
[[ $(stat -c %a /etc/miningcore/tls/stratum.pfx) == 640 ]]
grep -q 'go-pool-four-port-dgb-pilot-v1' "$WEB_CANDIDATE"
if grep -qE '4132|4133|4134|4135' "$WEB_CANDIDATE"; then
    echo "Web candidate contains hard-coded DGB ports" >&2
    exit 1
else
    rc=$?
    (( rc == 1 )) || exit "$rc"
fi
for port in "${PORTS[@]}"; do
    ss -H -lntp "sport = :$port" | grep -q 'Miningcore'
done
share_gate_epoch=$(sudo -u postgres psql -Atqc "select extract(epoch from clock_timestamp())" miningcore)

if [[ ${PRECHECK_ONLY:-0} == 1 ]]; then
    trap - ERR INT TERM
    echo "precheck=ok"
    exit 0
fi

activated=1
echo "stage=activate-files"
systemctl stop miningcore
install -m 0640 -o root -g miningcore "$CANDIDATE" /etc/miningcore/config.json
ln -sfn "$RELEASE" /opt/miningcore
install -m 0644 -o root -g root "$WEB_CANDIDATE" /var/www/miningcore-webui/index.html
install -m 0755 -o root -g root "$HOOK_CANDIDATE" /etc/letsencrypt/renewal-hooks/deploy/miningcore-stratum-pfx.sh
install -m 0644 -o root -g root "$NGINX_CANDIDATE" /etc/nginx/nginx.conf
systemctl daemon-reload
nginx -t
systemctl start miningcore
systemctl reload nginx

for _ in $(seq 1 60); do
    all_ports_ready=1
    for port in "${PORTS[@]}"; do
        if ! ss -H -lnt "sport = :$port" | grep -q .; then
            all_ports_ready=0
            break
        fi
    done
    if systemctl is-active --quiet miningcore && (( all_ports_ready )) &&
       curl -fsS http://127.0.0.1:4000/api/health-check >/dev/null; then
        break
    fi
    sleep 1
done
systemctl is-active --quiet miningcore
curl -fsS http://127.0.0.1:4000/api/health-check >/dev/null
for port in "${PORTS[@]}"; do ss -H -lnt "sport = :$port" | grep -q .; done
echo "stage=listeners-ready"

profile=$(curl -fsS http://127.0.0.1:4000/api/pools/digibyte/mining-profile)
printf '%s' "$profile" | jq -e '.algorithm=="SHA256D" and .difficultyFactor==2428 and .shareInterval==10.43 and ([.endpoints[].port]|sort)==[4132,4133,4134,4135]' >/dev/null
pools=$(curl -fsS http://127.0.0.1:4000/api/pools)
if grep -qiE 'tlsPfx(File|Password)|stratum-pfx' <<<"$pools"; then
    echo "Public pools API exposed a TLS secret field" >&2
    exit 1
else
    rc=$?
    (( rc == 1 )) || exit "$rc"
fi
echo "stage=api-sanitized"

python3 - <<'PY'
import json
import socket
import ssl
import subprocess
import urllib.parse
import urllib.request

config = json.loads(subprocess.check_output(['cat', '/etc/miningcore/config.json']))
pool = next(item for item in config['pools'] if item['id'] == 'digibyte')
address = pool['address']
cases = [
    (4132, False, 'x', 2428, 'automatic'),
    (4133, True, 'sd=13869', 13869, 'smartstart'),
    (4134, False, 'x', 242800, 'automatic'),
    (4135, True, 'd=242800', 242800, 'fixed'),
]

def send(stream, payload):
    stream.write((json.dumps(payload, separators=(',', ':')) + '\n').encode())
    stream.flush()

for port, use_tls, password, expected, mode in cases:
    worker = f'activation-{port}'
    connection = socket.create_connection(('127.0.0.1', port), timeout=8)
    transport = 'tcp'
    if use_tls:
        context = ssl.create_default_context()
        context.minimum_version = ssl.TLSVersion.TLSv1_2
        connection = context.wrap_socket(connection, server_hostname='eu.go-poolmining.com')
        transport = connection.version()
        assert transport in ('TLSv1.2', 'TLSv1.3')
    connection.settimeout(8)
    stream = connection.makefile('rwb', buffering=0)
    send(stream, {'id': 1, 'method': 'mining.subscribe', 'params': ['go-pool-dgb-activation/1.0']})
    subscribed = False
    difficulty = None
    job = None
    for _ in range(12):
        message = json.loads(stream.readline())
        if message.get('id') == 1 and message.get('result'):
            subscribed = True
        if message.get('method') == 'mining.set_difficulty':
            difficulty = float(message['params'][0])
        if subscribed:
            break
    assert subscribed
    send(stream, {'id': 2, 'method': 'mining.authorize', 'params': [address + '.' + worker, password]})
    authorized = False
    for _ in range(40):
        message = json.loads(stream.readline())
        if message.get('id') == 2:
            authorized = message.get('result') is True
        elif message.get('method') == 'mining.set_difficulty':
            difficulty = float(message['params'][0])
        elif message.get('method') == 'mining.notify':
            job = message['params']
        if authorized and job is not None and difficulty == expected:
            break
    assert authorized and job is not None and difficulty == expected
    live_url = 'http://127.0.0.1:4000/api/pools/digibyte/miners/' + urllib.parse.quote(address, safe='') + '/live'
    live = json.load(urllib.request.urlopen(live_url, timeout=5))
    assert live['workers'][worker]['difficultyMode'] == mode
    assert float(live['workers'][worker]['currentDifficulty']) == expected
    send(stream, {'id': 3, 'method': 'mining.submit', 'params': [address + '.' + worker, job[0], '00000000', job[7], '00000000']})
    for _ in range(12):
        message = json.loads(stream.readline())
        if message.get('id') == 3:
            assert message.get('error') is not None or message.get('result') is False
            break
    else:
        raise AssertionError('missing invalid-share response')
    connection.close()
    print(f'port={port} transport={transport} authorize=ok mode={mode} diff={int(difficulty)} job=ok invalid-share=rejected')

for version, expected in ((ssl.TLSVersion.TLSv1_2, 'TLSv1.2'), (ssl.TLSVersion.TLSv1_3, 'TLSv1.3')):
    for port in (4133, 4135):
        context = ssl.create_default_context()
        context.minimum_version = version
        context.maximum_version = version
        with context.wrap_socket(socket.create_connection(('127.0.0.1', port), timeout=8), server_hostname='eu.go-poolmining.com') as connection:
            assert connection.version() == expected
print('tls12=tls13=certificate-hostname-ok')
PY
echo "stage=stratum-smoke-ok"
deadline=$((SECONDS+180))
fresh_shares=0
while (( SECONDS < deadline )); do
    fresh_shares=$(sudo -u postgres psql -Atqc "select count(*) from shares where poolid='digibyte' and created > to_timestamp($share_gate_epoch)" miningcore)
    (( fresh_shares > 0 )) && break
    sleep 5
done
(( fresh_shares > 0 ))
echo "stage=fresh-share-ok count=$fresh_shares"
public_page=$(curl -fsS https://$DOMAIN/)
grep -q 'go-pool-four-port-dgb-pilot-v1' <<<"$public_page"
echo "stage=public-website-ok"
[[ $(tls_protocols /etc/nginx/nginx.conf) == 'ssl_protocols TLSv1.2 TLSv1.3;' ]]
[[ -x /etc/letsencrypt/renewal-hooks/deploy/miningcore-stratum-pfx.sh ]]

trap - ERR INT TERM
activated=0
echo "activation=ok fresh-accepted-shares=$fresh_shares"
