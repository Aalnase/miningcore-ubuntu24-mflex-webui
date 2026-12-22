#!/usr/bin/env bash
set -euo pipefail

: "${BACKUP:?BACKUP is required}"
: "${CANDIDATE:?CANDIDATE is required}"
RELEASE=${RELEASE:-/opt/miningcore-releases/dgb-four-port-20260805T030028Z}
ROLLBACK="$BACKUP/rollback.sh"
DOMAIN=eu.go-poolmining.com
POOLS=(mflex hypercoin litecoincash bch-nmc digibyte)
SHARE_POOLS=(mflex hypercoin litecoincash)
PORTS=(3332 3333 3334 3335 3532 3533 3534 3535 4132 4133 4134 4135 4232 4233 4234 4235 4332 4333 4334 4335)
activated=0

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

systemctl is-active --quiet miningcore
systemctl is-active --quiet nginx
[[ -x "$RELEASE/Miningcore" && -r "$CANDIDATE" && -x "$ROLLBACK" ]]
cmp -s /etc/miningcore/config.json "$BACKUP/config.json"
[[ $(readlink -f /opt/miningcore) == $(<"$BACKUP/active-release-path.txt") ]]
jq empty "$CANDIDATE"
for pool in "${POOLS[@]}"; do
    jq -e --arg pool "$pool" 'any(.pools[]; .id==$pool and .enabled==true)' "$CANDIDATE" >/dev/null
done
jq -e '
  def valid($id; $normalTcp; $normalTls; $highTcp; $highTls):
    (.pools[] | select(.id==$id)) as $p |
    $p.miningProfile.enabled==true and $p.miningProfile.algorithm=="SHA256D" and
    $p.miningProfile.difficultyFactor==2428 and $p.miningProfile.shareInterval==10.43 and
    $p.miningProfile.expectedSharesPerSecond==0.0959 and $p.miningProfile.highEndThreshold==50 and
    ($p.ports[($normalTcp|tostring)].name=="normal-tcp") and
    ($p.ports[($normalTls|tostring)].name=="normal-tls") and ($p.ports[($normalTls|tostring)].tls==true) and
    ($p.ports[($highTcp|tostring)].name=="high-end-tcp") and
    ($p.ports[($highTls|tostring)].name=="high-end-tls") and ($p.ports[($highTls|tostring)].tls==true) and
    ([($normalTcp|tostring),($normalTls|tostring)] | all(. as $k | $p.ports[$k].difficulty==2428 and $p.ports[$k].varDiff.minDiff==16)) and
    ([($highTcp|tostring),($highTls|tostring)] | all(. as $k | $p.ports[$k].difficulty==242800 and $p.ports[$k].varDiff.minDiff==121400)) and
    ([$normalTcp,$normalTls,$highTcp,$highTls] | all(. as $n | ($p.ports[($n|tostring)].varDiff.targetTime==10.43) and ($p.ports[($n|tostring)].varDiff.maxDiff==null) and ($p.ports[($n|tostring)].varDiff.maxDelta==null)));
  valid("mflex";3332;3333;3334;3335) and
  valid("hypercoin";3533;3532;3534;3535) and
  valid("litecoincash";4233;4232;4234;4235) and
  valid("bch-nmc";4332;4333;4334;4335) and
  ((.pools[] | select(.id=="digibyte") | .ports | keys | map(tonumber) | sort)==[4132,4133,4134,4135])
' "$CANDIDATE" >/dev/null
sudo -u miningcore "$RELEASE/Miningcore" -c "$CANDIDATE" -dc >/dev/null
bash -n "$ROLLBACK"
openssl x509 -in "/etc/letsencrypt/live/$DOMAIN/cert.pem" -noout -checkend 604800 >/dev/null
openssl pkcs12 -in /etc/miningcore/tls/stratum.pfx -passin file:/etc/miningcore/tls/stratum-pfx.pass -noout >/dev/null
for port in "${PORTS[@]}"; do
    ss -H -lntp "sport = :$port" | grep -q Miningcore
done
share_gate_epoch=$(sudo -u postgres psql -Atqc "select extract(epoch from clock_timestamp())" miningcore)

if [[ ${PRECHECK_ONLY:-0} == 1 ]]; then
    trap - ERR INT TERM
    echo "precheck=ok"
    exit 0
fi

activated=1
systemctl stop miningcore
install -m 0640 -o root -g miningcore "$CANDIDATE" /etc/miningcore/config.json
ln -sfn "$RELEASE" /opt/miningcore
systemctl daemon-reload
systemctl start miningcore

for _ in $(seq 1 60); do
    all_ports_ready=1
    for port in "${PORTS[@]}"; do
        if ! ss -H -lnt "sport = :$port" | grep -q .; then
            all_ports_ready=0
            break
        fi
    done
    if systemctl is-active --quiet miningcore && (( all_ports_ready )) && curl -fsS http://127.0.0.1:4000/api/health-check >/dev/null; then
        break
    fi
    sleep 1
done
systemctl is-active --quiet miningcore
for port in "${PORTS[@]}"; do ss -H -lnt "sport = :$port" | grep -q .; done

for pool in "${POOLS[@]}"; do
    profile=$(curl -fsS "http://127.0.0.1:4000/api/pools/$pool/mining-profile")
    printf '%s' "$profile" | jq -e '.algorithm=="SHA256D" and .difficultyFactor==2428 and .shareInterval==10.43 and (.endpoints|length)==4' >/dev/null
done
pools_json=$(curl -fsS http://127.0.0.1:4000/api/pools)
if grep -qiE 'tlsPfx(File|Password)|stratum-pfx' <<<"$pools_json"; then
    echo "Public pools API exposed a TLS secret field" >&2
    exit 1
else
    rc=$?
    (( rc == 1 )) || exit "$rc"
fi

python3 - <<'PY'
import json
import socket
import ssl
import urllib.parse
import urllib.request

DOMAIN = 'eu.go-poolmining.com'
layouts = {
    'mflex': (3332, 3333, 3334, 3335),
    'hypercoin': (3533, 3532, 3534, 3535),
    'litecoincash': (4233, 4232, 4234, 4235),
    'bch-nmc': (4332, 4333, 4334, 4335),
}
with open('/etc/miningcore/config.json', encoding='utf-8') as stream:
    config = json.load(stream)
addresses = {pool['id']: pool['address'] for pool in config['pools'] if pool['id'] in layouts}

def send(stream, payload):
    stream.write((json.dumps(payload, separators=(',', ':')) + '\n').encode())
    stream.flush()

for pool_id, (normal_tcp, normal_tls, high_tcp, high_tls) in layouts.items():
    cases = ((normal_tcp, False, 'x', 2428, 'automatic'),
             (normal_tls, True, 'sd=13869', 13869, 'smartstart'),
             (high_tcp, False, 'x', 242800, 'automatic'),
             (high_tls, True, 'd=242800', 242800, 'fixed'))
    for port, use_tls, password, expected, mode in cases:
        worker = f'rollout-{port}'
        connection = socket.create_connection(('127.0.0.1', port), timeout=8)
        transport = 'tcp'
        if use_tls:
            context = ssl.create_default_context()
            context.minimum_version = ssl.TLSVersion.TLSv1_2
            connection = context.wrap_socket(connection, server_hostname=DOMAIN)
            transport = connection.version()
            assert transport in ('TLSv1.2', 'TLSv1.3')
        connection.settimeout(8)
        stream = connection.makefile('rwb', buffering=0)
        send(stream, {'id': 1, 'method': 'mining.subscribe', 'params': ['go-pool-rollout/1.0']})
        send(stream, {'id': 2, 'method': 'mining.authorize', 'params': [addresses[pool_id] + '.' + worker, password]})
        authorized = False
        difficulty = None
        job = None
        for _ in range(50):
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
        live_url = f'http://127.0.0.1:4000/api/pools/{pool_id}/miners/' + urllib.parse.quote(addresses[pool_id], safe='') + '/live'
        live = json.load(urllib.request.urlopen(live_url, timeout=5))
        assert live['workers'][worker]['difficultyMode'] == mode
        send(stream, {'id': 3, 'method': 'mining.submit', 'params': [addresses[pool_id] + '.' + worker, job[0], '00000000', job[7], '00000000']})
        for _ in range(12):
            message = json.loads(stream.readline())
            if message.get('id') == 3:
                assert message.get('error') is not None or message.get('result') is False
                break
        else:
            raise AssertionError('missing invalid-share response')
        connection.close()
        print(f'pool={pool_id} port={port} transport={transport} mode={mode} invalid-share=rejected')

for version, expected in ((ssl.TLSVersion.TLSv1_2, 'TLSv1.2'), (ssl.TLSVersion.TLSv1_3, 'TLSv1.3')):
    for port in (3333, 3532, 4232, 4333, 3335, 3535, 4235, 4335):
        context = ssl.create_default_context()
        context.minimum_version = version
        context.maximum_version = version
        with context.wrap_socket(socket.create_connection(('127.0.0.1', port), timeout=8), server_hostname=DOMAIN) as connection:
            assert connection.version() == expected
PY

deadline=$((SECONDS+240))
for pool in "${SHARE_POOLS[@]}"; do
    fresh_shares=0
    while (( SECONDS < deadline )); do
        fresh_shares=$(sudo -u postgres psql -Atqc "select count(*) from shares where poolid='$pool' and created > to_timestamp($share_gate_epoch)" miningcore)
        (( fresh_shares > 0 )) && break
        sleep 5
    done
    (( fresh_shares > 0 ))
    echo "fresh-share pool=$pool count=$fresh_shares"
done

trap - ERR INT TERM
activated=0
echo "activation=ok"
