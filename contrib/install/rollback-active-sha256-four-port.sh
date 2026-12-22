#!/usr/bin/env bash
set -euo pipefail
backup=${1:?usage: rollback-active-sha256-four-port BACKUP_DIR}
[[ -d "$backup" ]]
for file in config.json active-release-path.txt miningcore-webui.tar.gz nginx.tar.gz miningcore-tls.tar.gz letsencrypt-hooks.tar.gz; do
    [[ -r "$backup/$file" ]]
done
active=$(<"$backup/active-release-path.txt")
[[ -x "$active/Miningcore" ]]
systemctl stop miningcore
install -m 0640 -o root -g miningcore "$backup/config.json" /etc/miningcore/config.json
rm -rf /var/www/miningcore-webui
mkdir -p /var/www
 tar -C /var/www -xzf "$backup/miningcore-webui.tar.gz"
rm -rf /etc/nginx
 tar -C /etc -xzf "$backup/nginx.tar.gz"
rm -rf /etc/miningcore/tls
mkdir -p /etc/miningcore
 tar -C /etc/miningcore -xzf "$backup/miningcore-tls.tar.gz"
rm -rf /etc/letsencrypt/renewal-hooks/deploy
mkdir -p /etc/letsencrypt/renewal-hooks
 tar -C /etc/letsencrypt/renewal-hooks -xzf "$backup/letsencrypt-hooks.tar.gz"
ln -sfn "$active" /opt/miningcore
systemctl daemon-reload
nginx -t
systemctl reload nginx
systemctl start miningcore
ports=(3332 3333 3334 3335 3532 3533 3534 3535 4132 4133 4134 4135 4232 4233 4234 4235 4332 4333 4334 4335)
ready=0
for _ in $(seq 1 60); do
    if systemctl is-active --quiet miningcore && curl -fsS http://127.0.0.1:4000/api/health-check >/dev/null 2>&1; then
        ports_ready=1
        for port in "${ports[@]}"; do
            if ! ss -H -lnt "sport = :$port" | grep -q .; then
                ports_ready=0
                break
            fi
        done
        if (( ports_ready )); then ready=1; break; fi
    fi
    sleep 1
done
(( ready ))
cmp -s /etc/miningcore/config.json "$backup/config.json"
[[ $(readlink -f /opt/miningcore) == "$active" ]]
echo "rollback=ok"
