#!/usr/bin/env bash
set -euo pipefail

DB_NAME=${MININGCORE_DB_NAME:-miningcore}
POOL_ID=${MININGCORE_POOL_ID:-mflex}
ACCOUNTING_POOL_ID="${POOL_ID}:fb"
BACKUP_ROOT=${MININGCORE_BACKUP_ROOT:-/var/backups/mflex-fb-payout}
MAX_BACKUP_AGE_HOURS="${MAX_BACKUP_AGE_HOURS:-36}"

if [[ ! "$MAX_BACKUP_AGE_HOURS" =~ ^[0-9]{1,5}$ ]] ||
   (( 10#$MAX_BACKUP_AGE_HOURS < 1 || 10#$MAX_BACKUP_AGE_HOURS > 87600 )); then
  echo "MAX_BACKUP_AGE_HOURS must be a decimal integer between 1 and 87600" >&2
  exit 1
fi
if [[ ! "$BACKUP_ROOT" =~ ^/var/backups/mflex-fb-payout(/[A-Za-z0-9_.-]+)*$ ]]; then
  echo "MININGCORE_BACKUP_ROOT must be a normalized path below /var/backups/mflex-fb-payout" >&2
  exit 1
fi

problems=()
for service in miningcore.service multiflexd.service fractald.service postgresql@18-main.service; do
  if ! systemctl is-active --quiet "$service"; then
    problems+=("service:$service")
  fi
done

read -r open_count ambiguous_count max_age_minutes < <(
  sudo -n -u postgres psql -v ON_ERROR_STOP=1 \
    -v pool_id="$POOL_ID" \
    -v accounting_pool_id="$ACCOUNTING_POOL_ID" \
    -d "$DB_NAME" -At -F ' ' <<'SQL'
SELECT count(*),
       count(*) FILTER (WHERE status IN ('broadcasting','unknown','failed','identity_mismatch')),
       COALESCE(floor(EXTRACT(EPOCH FROM (now() - min(updated))) / 60), 0)::bigint
FROM payout_outbox
WHERE poolid IN (:'pool_id', :'accounting_pool_id')
  AND status IN ('prepared','broadcasting','broadcast','unknown','failed','identity_mismatch');
SQL
)

if (( ambiguous_count > 0 )); then
  problems+=("outbox:ambiguous=$ambiguous_count")
fi
if (( open_count > 0 && max_age_minutes > 30 )); then
  problems+=("outbox:age_minutes=$max_age_minutes")
fi

chain_json=$(sudo -n -u fractal /opt/fractal/fractal-cli \
  -conf=/etc/fractal/fractal.conf -datadir=/var/lib/fractal getblockchaininfo)
blocks=$(jq -r '.blocks' <<<"$chain_json")
headers=$(jq -r '.headers' <<<"$chain_json")
progress=$(jq -r '.verificationprogress' <<<"$chain_json")
if [[ "$blocks" != "$headers" ]]; then
  problems+=("fractal:unsynced=$blocks/$headers")
fi

latest_epoch=$(python3 - "$BACKUP_ROOT" <<'PY'
import os
import stat
import sys

root = sys.argv[1]
flags = os.O_RDONLY | os.O_DIRECTORY | os.O_CLOEXEC | os.O_NOFOLLOW
fd = os.open("/", flags)
try:
    for component in root.split("/")[1:]:
        next_fd = os.open(component, flags, dir_fd=fd)
        os.close(fd)
        fd = next_fd
        st = os.fstat(fd)
        if st.st_uid != 0 or st.st_mode & 0o022:
            raise SystemExit(f"untrusted backup path component: {component}")

    mtimes = []
    with os.scandir(fd) as entries:
        for entry in entries:
            if entry.is_dir(follow_symlinks=False):
                mtimes.append(entry.stat(follow_symlinks=False).st_mtime)
    if mtimes:
        print(int(max(mtimes)))
finally:
    os.close(fd)
PY
)
if [[ -z "$latest_epoch" ]]; then
  problems+=("backup:missing")
else
  now_epoch=$(date +%s)
  age_hours=$(python3 - "$now_epoch" "$latest_epoch" <<'PY'
import sys

now_epoch, latest_epoch = map(int, sys.argv[1:])
print(max(0, (now_epoch - latest_epoch) // 3600))
PY
)
  if (( age_hours > MAX_BACKUP_AGE_HOURS )); then
    problems+=("backup:age_hours=$age_hours")
  fi
fi

if (( ${#problems[@]} > 0 )); then
  message="MFLEX FB payout watchdog ALERT: ${problems[*]}"
  logger -p daemon.err -t miningcore-fb-watchdog -- "$message"
  printf '%s\n' "$message"
  exit 2
fi

printf 'MFLEX FB payout watchdog OK: blocks=%s progress=%s open_outbox=%s\n' \
  "$blocks" "$progress" "$open_count"
