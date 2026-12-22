#!/usr/bin/env bash
set -Eeuo pipefail

DOMAIN="${WEBUI_DOMAIN:-}"
EMAIL="${LETSENCRYPT_EMAIL:-}"
WEBROOT="${WEBUI_ROOT:-/var/www/miningcore-webui}"
API_UPSTREAM="${MININGCORE_API_UPSTREAM:-http://127.0.0.1:4000/api/}"
POOL_ID="${MININGCORE_POOL_ID:-mflex}"
STRATUM_PORT="${MININGCORE_POOL_PORT:-3333}"
LOGO_URL="${MFLEX_LOGO_URL:-https://explorer.multiflexcoin.com/img/page-title-img.png}"
WEBUI_TRANSACTION_ROOT=/var/lib/aalnase-pool-webui-installer

require_exact_ubuntu_24_04() {
  . /etc/os-release
  if [[ "${ID:-}" != "ubuntu" || "${VERSION_ID:-}" != "24.04" ]]; then
    echo "This WebUI installer requires exactly Ubuntu 24.04. Detected: ${PRETTY_NAME:-unknown}" >&2
    exit 1
  fi
}

validate_webui_settings() {
  local api_port

  case "${WEBUI_ENABLE_HTTPS:-true}" in
    true|false) ;;
    *) echo "WEBUI_ENABLE_HTTPS must be 'true' or 'false'" >&2; exit 1 ;;
  esac

  if (( ${#DOMAIN} > 253 )) ||
     [[ ! "$DOMAIN" =~ ^([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,63}$ ]]; then
    echo "WEBUI_DOMAIN must be a valid DNS hostname" >&2
    exit 1
  fi
  if [[ "${WEBUI_ENABLE_HTTPS:-true}" == "true" &&
        ! "$EMAIL" =~ ^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,63}$ ]]; then
    echo "LETSENCRYPT_EMAIL must be a valid email address when HTTPS is enabled" >&2
    exit 1
  fi
  if [[ ! "$POOL_ID" =~ ^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$ ]]; then
    echo "MININGCORE_POOL_ID contains invalid characters" >&2
    exit 1
  fi
  if [[ ! "$STRATUM_PORT" =~ ^[0-9]{1,5}$ ]] ||
     (( 10#$STRATUM_PORT < 1 || 10#$STRATUM_PORT > 65535 )); then
    echo "MININGCORE_POOL_PORT must be an integer between 1 and 65535" >&2
    exit 1
  fi
  if [[ ! "$WEBROOT" =~ ^/var/www/[A-Za-z0-9_-]+$ ]]; then
    echo "WEBUI_ROOT must be a normalized absolute path and direct child of /var/www" >&2
    exit 1
  fi
  if [[ ! "$API_UPSTREAM" =~ ^http://127\.0\.0\.1:([0-9]{1,5})/api/$ ]]; then
    echo "MININGCORE_API_UPSTREAM must use http://127.0.0.1:<port>/api/" >&2
    exit 1
  fi
  api_port="${BASH_REMATCH[1]}"
  if (( 10#$api_port < 1 || 10#$api_port > 65535 )); then
    echo "MININGCORE_API_UPSTREAM must use http://127.0.0.1:<port>/api/" >&2
    exit 1
  fi
  if [[ ! "$LOGO_URL" =~ ^https://[^[:space:]]+$ ]]; then
    echo "MFLEX_LOGO_URL must be an HTTPS URL without whitespace" >&2
    exit 1
  fi
}

validate_webui_recovery_settings() {
  if (( ${#DOMAIN} > 253 )) ||
     [[ ! "$DOMAIN" =~ ^([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,63}$ ]]; then
    echo "WEBUI_DOMAIN must be a valid DNS hostname for recovery" >&2
    return 1
  fi
  if [[ ! "$WEBROOT" =~ ^/var/www/[A-Za-z0-9_-]+$ ]]; then
    echo "WEBUI_ROOT must be a normalized direct child of /var/www for recovery" >&2
    return 1
  fi
}

validate_root_owned_directory() {
  local path="$1"
  local uid mode

  if [[ -L "$path" ]] || [[ ! -d "$path" ]]; then
    echo "$path must be a real directory, not a symlink" >&2
    exit 1
  fi
  read -r uid mode < <(stat -c '%u %a' -- "$path")
  if [[ "$uid" != "0" ]] || (( (8#$mode & 8#022) != 0 )); then
    echo "$path must be root-owned and not group/world-writable" >&2
    exit 1
  fi
}

validate_webui_path_security() {
  local path

  validate_root_owned_directory /
  validate_root_owned_directory /var
  for path in /var/www "$WEBROOT" "$WEBROOT/assets"; do
    if [[ -e "$path" ]] || [[ -L "$path" ]]; then
      validate_root_owned_directory "$path"
    fi
  done
  if [[ -L "$WEBROOT/index.html" ]]; then
    echo "$WEBROOT/index.html must not be a symlink" >&2
    exit 1
  fi
  if [[ -e "$WEBROOT/index.html" ]] && [[ ! -f "$WEBROOT/index.html" ]]; then
    echo "$WEBROOT/index.html must be a regular file" >&2
    exit 1
  fi
  if [[ -L "$WEBROOT/assets/mflex.png" ]]; then
    echo "$WEBROOT/assets/mflex.png must not be a symlink" >&2
    exit 1
  fi
  if [[ -e "$WEBROOT/assets/mflex.png" ]] && [[ ! -f "$WEBROOT/assets/mflex.png" ]]; then
    echo "$WEBROOT/assets/mflex.png must be a regular file" >&2
    exit 1
  fi
}

validate_png() {
  python3 - "$1" <<'PY'
import os
import sys

path = sys.argv[1]
size = os.stat(path, follow_symlinks=False).st_size
if size < 24 or size > 5 * 1024 * 1024:
    raise SystemExit("logo must be between 24 bytes and 5 MiB")
with open(path, "rb") as stream:
    if stream.read(8) != b"\x89PNG\r\n\x1a\n":
        raise SystemExit("logo response is not a PNG")
PY
}

publish_managed_file() {
  local candidate="$1" target="$2" links parent parent_uid parent_mode
  parent="${target%/*}"
  if [[ -L "$parent" || ! -d "$parent" ]]; then
    echo "Managed-file parent must be a real directory: $parent" >&2
    return 1
  fi
  read -r parent_uid parent_mode < <(stat -c '%u %a' -- "$parent")
  if [[ "$parent_uid" != 0 ]] || (( (8#$parent_mode & 8#022) != 0 )); then
    echo "Managed-file parent must be root-owned and not group/world-writable: $parent" >&2
    return 1
  fi
  if [[ -L "$target" ]]; then
    echo "Refusing managed-file publication through symbolic link $target" >&2
    return 1
  fi
  if [[ -e "$target" ]]; then
    if [[ ! -f "$target" ]]; then
      echo "Managed target must be a regular file or absent: $target" >&2
      return 1
    fi
    links="$(stat -c '%h' -- "$target")"
    if [[ "$links" != 1 ]]; then
      echo "Refusing hard-linked managed target $target" >&2
      return 1
    fi
  fi
  if [[ -L "$candidate" || ! -f "$candidate" || "$(stat -c '%h' -- "$candidate")" != 1 ]]; then
    echo "Managed-file candidate is unsafe: $candidate" >&2
    return 1
  fi
  if [[ "$(stat -c '%d' -- "$candidate")" != "$(stat -c '%d' -- "$parent")" ]]; then
    echo "Managed-file candidate must be on the target filesystem: $target" >&2
    return 1
  fi
  sync -f -- "$candidate"
  mv -fT -- "$candidate" "$target"
  sync -f -- "$parent"
}

write_webui_transaction_file() {
  local key="$1" value="${2-}" candidate
  [[ "$key" =~ ^[A-Za-z0-9._-]+$ ]] || {
    echo "Invalid WebUI transaction key: $key" >&2
    return 1
  }
  candidate="$(mktemp -p "$WEBUI_TRANSACTION_DIR" ".state-${key}.XXXXXXXX")"
  chown root:root "$candidate"
  chmod 0600 "$candidate"
  printf '%s\n' "$value" > "$candidate"
  sync -f -- "$candidate"
  mv -fT -- "$candidate" "$WEBUI_TRANSACTION_DIR/$key"
  sync -f -- "$WEBUI_TRANSACTION_DIR"
}

validate_webui_transaction_file() {
  local key="$1" path="$WEBUI_TRANSACTION_DIR/$1"
  [[ "$key" =~ ^[A-Za-z0-9._-]+$ ]] || return 1
  if [[ -L "$path" || ! -f "$path" ||
        "$(stat -c '%u:%a:%h' -- "$path")" != 0:600:1 ]]; then
    echo "Missing or unsafe WebUI transaction state: $path" >&2
    return 1
  fi
}

read_webui_transaction_file() {
  local key="$1"
  validate_webui_transaction_file "$key" || return 1
  IFS= read -r REPLY < "$WEBUI_TRANSACTION_DIR/$key" || [[ -z "$REPLY" ]]
  printf '%s' "$REPLY"
}

prepare_webui_recovery_settings() {
  local phase
  phase="$(read_webui_transaction_file phase)" || return 1
  if [[ "$phase" == initializing ]]; then
    return 0
  fi
  [[ "$phase" == active ]] || {
    echo "Unsupported WebUI transaction phase: $phase" >&2
    return 1
  }
  DOMAIN="$(read_webui_transaction_file domain)" || return 1
  WEBROOT="$(read_webui_transaction_file webroot)" || return 1
  validate_webui_recovery_settings
}

sync_webui_tree_durable() {
  local path="$1"
  if [[ -f "$path" ]]; then
    sync -f -- "$path"
  elif [[ -d "$path" ]]; then
    find "$path" -xdev -type f -exec sync -f -- {} +
    find "$path" -xdev -depth -type d -exec sync -f -- {} +
  fi
  sync -f -- "${path%/*}"
}

discard_webui_transaction() {
  local parent cleanup
  parent="${WEBUI_TRANSACTION_DIR%/*}"
  cleanup="$parent/.transaction-cleanup"
  [[ ! -e "$cleanup" && ! -L "$cleanup" ]] || return 1
  mv -T -- "$WEBUI_TRANSACTION_DIR" "$cleanup"
  sync -f -- "$parent"
  if [[ "${WEBUI_TRANSACTION_OWNER:-self}" == parent ]]; then
    return 0
  fi
  rm -rf --one-file-system -- "$cleanup"
  sync -f -- "$parent"
}

cleanup_discarded_webui_transaction() {
  local cleanup="$WEBUI_TRANSACTION_ROOT/.transaction-cleanup"
  if [[ ! -e "$cleanup" && ! -L "$cleanup" ]]; then
    return 0
  fi
  if [[ -L "$cleanup" || ! -d "$cleanup" ||
        "$(stat -c '%u:%a' -- "$cleanup")" != 0:700 ]]; then
    echo "Unsafe discarded WebUI transaction: $cleanup" >&2
    return 1
  fi
  rm -rf --one-file-system -- "$cleanup"
  sync -f -- "$WEBUI_TRANSACTION_ROOT"
}

snapshot_webui_path() {
  local path="$1" key="$2" allow_links="${3:-false}" unsafe
  if [[ -L "$path" ]]; then
    echo "Refusing transaction backup of top-level symbolic link $path" >&2
    return 1
  fi
  if [[ -e "$path" ]]; then
    if [[ -f "$path" && "$(stat -c '%h' -- "$path")" != 1 ]]; then
      echo "Refusing transaction backup of hard-linked file $path" >&2
      return 1
    fi
    if [[ -d "$path" ]]; then
      unsafe="$(find "$path" -xdev -type f -links +1 -print -quit)"
      [[ -z "$unsafe" ]] || { echo "Refusing hard-linked transaction entry $unsafe" >&2; return 1; }
      if [[ "$allow_links" != true ]]; then
        unsafe="$(find "$path" -xdev -type l -print -quit)"
        [[ -z "$unsafe" ]] || { echo "Refusing symbolic-link transaction entry $unsafe" >&2; return 1; }
      fi
    fi
    tar --acls --xattrs --xattrs-include='*' --numeric-owner --selinux \
      -cpf "$WEBUI_TRANSACTION_DIR/$key.tar" -C "${path%/*}" "${path##*/}"
    chown root:root "$WEBUI_TRANSACTION_DIR/$key.tar"
    chmod 0600 "$WEBUI_TRANSACTION_DIR/$key.tar"
    sync -f -- "$WEBUI_TRANSACTION_DIR/$key.tar"
    write_webui_transaction_file "$key.exists" true
  else
    write_webui_transaction_file "$key.absent" true
  fi
}

restore_webui_path() {
  local path="$1" key="$2" stage displaced
  local exists_marker="$WEBUI_TRANSACTION_DIR/$key.exists"
  local absent_marker="$WEBUI_TRANSACTION_DIR/$key.absent"
  local exists_state=false absent_state=false
  if [[ -e "$exists_marker" || -L "$exists_marker" ]]; then
    validate_webui_transaction_file "$key.exists" && exists_state=true
  fi
  if [[ -e "$absent_marker" || -L "$absent_marker" ]]; then
    validate_webui_transaction_file "$key.absent" && absent_state=true
  fi
  if [[ "$exists_state" == "$absent_state" ]]; then
    echo "Invalid WebUI rollback decision for $path" >&2
    return 1
  fi
  if [[ -f "$exists_marker" ]]; then
    if [[ -L "$WEBUI_TRANSACTION_DIR/$key.tar" ||
          ! -f "$WEBUI_TRANSACTION_DIR/$key.tar" ||
          "$(stat -c '%u:%a:%h' -- "$WEBUI_TRANSACTION_DIR/$key.tar")" != 0:600:1 ]]; then
      echo "Invalid WebUI rollback archive for $path" >&2
      return 1
    fi
    stage="$(mktemp -d -p "${path%/*}" ".${path##*/}.rollback.XXXXXXXX")"
    tar --acls --xattrs --xattrs-include='*' --numeric-owner --selinux \
      -xpf "$WEBUI_TRANSACTION_DIR/$key.tar" -C "$stage"
    displaced="${path%/*}/.${path##*/}.rollback-old.$$"
    if [[ -e "$path" || -L "$path" ]]; then
      mv -T -- "$path" "$displaced"
    fi
    if ! mv -T -- "$stage/${path##*/}" "$path"; then
      [[ ! -e "$displaced" && ! -L "$displaced" ]] || mv -T -- "$displaced" "$path"
      rm -rf -- "$stage"
      return 1
    fi
    sync_webui_tree_durable "$path"
    rm -rf -- "$stage" "$displaced"
    sync -f -- "${path%/*}"
  else
    rm -rf -- "$path"
    sync -f -- "${path%/*}"
  fi
}

capture_webui_unit_state() {
  local unit="$1" prefix="$2" enabled active
  enabled="$(systemctl is-enabled "$unit" 2>/dev/null || true)"
  active="$(systemctl is-active "$unit" 2>/dev/null || true)"
  case "$enabled" in
    enabled|enabled-runtime|disabled|static|not-found) ;;
    *) echo "Refusing unsupported systemd enablement state '$enabled' for $unit" >&2; return 1 ;;
  esac
  case "$active" in
    active|inactive) ;;
    *) echo "Refusing unsupported systemd active state '$active' for $unit" >&2; return 1 ;;
  esac
  write_webui_transaction_file "$prefix.enabled" "$enabled"
  write_webui_transaction_file "$prefix.active" "$active"
}

restore_webui_unit_state() {
  local unit="$1" prefix="$2" was_enabled was_active failed=false
  was_enabled="$(read_webui_transaction_file "$prefix.enabled")" || return 1
  was_active="$(read_webui_transaction_file "$prefix.active")" || return 1
  if [[ "$was_enabled" == not-found ]]; then
    if systemctl cat "$unit" >/dev/null 2>&1; then
      systemctl disable "$unit" || failed=true
      systemctl stop "$unit" || failed=true
    fi
    [[ "$failed" == false ]]
    return
  fi
  systemctl cat "$unit" >/dev/null 2>&1 || { echo "Rollback cannot restore missing unit $unit" >&2; return 1; }
  case "$was_enabled" in
    enabled) systemctl disable "$unit" || failed=true; systemctl enable "$unit" || failed=true ;;
    enabled-runtime) systemctl disable "$unit" || failed=true; systemctl enable --runtime "$unit" || failed=true ;;
    disabled) systemctl disable "$unit" || failed=true ;;
    static) ;;
    *) echo "Rollback received unsupported systemd enablement state for $unit" >&2; failed=true ;;
  esac
  case "$was_active" in
    active) systemctl start "$unit" || failed=true ;;
    inactive) systemctl stop "$unit" || failed=true ;;
    *) echo "Rollback received unsupported systemd active state for $unit" >&2; failed=true ;;
  esac
  [[ "$failed" == false ]]
}

begin_webui_transaction() {
  local target=/etc/nginx/sites-available/miningcore-webui
  local enabled=/etc/nginx/sites-enabled/miningcore-webui
  local hook_dir=/etc/letsencrypt/renewal-hooks/deploy
  local old_enabled_target tar_help
  if [[ "${WEBUI_TRANSACTION_OWNER:-self}" == parent ]]; then
    [[ -n "${WEBUI_TRANSACTION_DIR:-}" &&
       "$WEBUI_TRANSACTION_DIR" == /var/lib/aalnase-pool-installer/transaction/webui ]] || {
      echo "Invalid parent WebUI transaction directory" >&2; return 1;
    }
    [[ ! -e "$WEBUI_TRANSACTION_DIR" && ! -L "$WEBUI_TRANSACTION_DIR" ]] || {
      echo "Parent WebUI transaction directory already exists" >&2; return 1;
    }
    install -d -o root -g root -m 0700 "$WEBUI_TRANSACTION_DIR"
    sync -f -- "${WEBUI_TRANSACTION_DIR%/*}"
  else
    if [[ -L "$WEBUI_TRANSACTION_ROOT" ||
          ( -e "$WEBUI_TRANSACTION_ROOT" && ! -d "$WEBUI_TRANSACTION_ROOT" ) ]]; then
      echo "Unsafe WebUI transaction root: $WEBUI_TRANSACTION_ROOT" >&2
      return 1
    fi
    install -d -o root -g root -m 0700 "$WEBUI_TRANSACTION_ROOT"
    cleanup_discarded_webui_transaction
    WEBUI_TRANSACTION_DIR="$WEBUI_TRANSACTION_ROOT/transaction"
    if [[ -e "$WEBUI_TRANSACTION_DIR" || -L "$WEBUI_TRANSACTION_DIR" ]]; then
      echo "Incomplete prior WebUI transaction found at $WEBUI_TRANSACTION_DIR; manual recovery is required" >&2
      return 1
    fi
    install -d -o root -g root -m 0700 "$WEBUI_TRANSACTION_DIR"
    sync -f -- "$WEBUI_TRANSACTION_ROOT"
  fi
  NGINX_TRANSACTION_ACTIVE=initializing
  write_webui_transaction_file phase initializing
  write_webui_transaction_file domain "$DOMAIN"
  write_webui_transaction_file webroot "$WEBROOT"
  tar_help="$(tar --help)"
  if ! grep -q -- '--acls' <<<"$tar_help" ||
     ! grep -q -- '--xattrs' <<<"$tar_help" ||
     ! grep -q -- '--selinux' <<<"$tar_help"; then
    echo "GNU tar ACL/xattr/SELinux support is required for exact WebUI transaction backups" >&2
    return 1
  fi
  if [[ -e "$enabled" && ! -L "$enabled" ]]; then
    echo "$enabled must be a symlink or absent" >&2
    return 1
  fi
  if [[ -L "$enabled" ]]; then
    old_enabled_target="$(readlink -- "$enabled")"
    write_webui_transaction_file enabled.target "$old_enabled_target"
  else
    write_webui_transaction_file enabled.absent true
  fi
  snapshot_webui_path "$WEBROOT" webroot
  snapshot_webui_path "$target" nginx-site
  snapshot_webui_path "$hook_dir" renewal-hook
  snapshot_webui_path "/etc/letsencrypt/live/$DOMAIN" letsencrypt-live true
  snapshot_webui_path "/etc/letsencrypt/archive/$DOMAIN" letsencrypt-archive
  snapshot_webui_path "/etc/letsencrypt/renewal/$DOMAIN.conf" letsencrypt-renewal
  snapshot_webui_path /etc/letsencrypt/accounts letsencrypt-accounts
  capture_webui_unit_state nginx OLD_NGINX
  capture_webui_unit_state certbot.timer OLD_CERTBOT_TIMER
  write_webui_transaction_file phase active
  NGINX_TRANSACTION_ACTIVE=true
}

begin_nginx_transaction() { begin_webui_transaction; }

rollback_webui_transaction() {
  local target=/etc/nginx/sites-available/miningcore-webui
  local enabled=/etc/nginx/sites-enabled/miningcore-webui
  local hook_dir=/etc/letsencrypt/renewal-hooks/deploy
  local temporary=/etc/nginx/sites-enabled/.miningcore-webui.rollback.$$
  local old_enabled_target phase failed=false
  phase="$(read_webui_transaction_file phase)" || {
    echo "Missing or unsafe WebUI transaction phase; refusing inferred rollback" >&2
    return 1
  }
  if [[ "$phase" == initializing ]]; then
    discard_webui_transaction
    NGINX_TRANSACTION_ACTIVE=false
    return
  fi
  [[ "$phase" == active ]] || {
    echo "Unsupported WebUI transaction phase: $phase" >&2
    return 1
  }
  set +e
  restore_webui_path /etc/letsencrypt/accounts letsencrypt-accounts || failed=true
  restore_webui_path "/etc/letsencrypt/renewal/$DOMAIN.conf" letsencrypt-renewal || failed=true
  restore_webui_path "/etc/letsencrypt/archive/$DOMAIN" letsencrypt-archive || failed=true
  restore_webui_path "/etc/letsencrypt/live/$DOMAIN" letsencrypt-live || failed=true
  restore_webui_path "$hook_dir" renewal-hook || failed=true
  restore_webui_path "$target" nginx-site || failed=true
  restore_webui_path "$WEBROOT" webroot || failed=true
  if [[ -f "$WEBUI_TRANSACTION_DIR/enabled.target" &&
        ! -L "$WEBUI_TRANSACTION_DIR/enabled.target" &&
        ! -e "$WEBUI_TRANSACTION_DIR/enabled.absent" ]]; then
    old_enabled_target="$(read_webui_transaction_file enabled.target)" || failed=true
    { ln -s -- "$old_enabled_target" "$temporary" && mv -fT -- "$temporary" "$enabled"; } || failed=true
  elif [[ -f "$WEBUI_TRANSACTION_DIR/enabled.absent" &&
          ! -L "$WEBUI_TRANSACTION_DIR/enabled.absent" &&
          ! -e "$WEBUI_TRANSACTION_DIR/enabled.target" ]]; then
    rm -f -- "$enabled" || failed=true
  else
    echo "Invalid WebUI enabled-site rollback decision" >&2
    failed=true
  fi
  sync -f -- "${enabled%/*}" || failed=true
  nginx -t || failed=true
  restore_webui_unit_state certbot.timer OLD_CERTBOT_TIMER || failed=true
  restore_webui_unit_state nginx OLD_NGINX || failed=true
  NGINX_TRANSACTION_ACTIVE=false
  if [[ "$failed" == true ]]; then
    echo "WebUI installation failed and rollback was incomplete; manual recovery is required from $WEBUI_TRANSACTION_DIR" >&2
    return 1
  fi
  discard_webui_transaction
}

rollback_nginx_transaction() { rollback_webui_transaction; }

commit_webui_transaction() {
  discard_webui_transaction
  NGINX_TRANSACTION_ACTIVE=false
}

commit_nginx_transaction() { commit_webui_transaction; }

webui_exit_handler() {
  local status="$?"
  trap - EXIT ERR
  rm -f -- "${logo_tmp:-}" "${index_tmp:-}" "${hook_tmp:-}"
  if (( status != 0 )); then
    if [[ "${NGINX_TRANSACTION_ACTIVE:-false}" == true ]]; then
      rollback_webui_transaction || status=1
    elif [[ "${NGINX_TRANSACTION_ACTIVE:-false}" == initializing ]]; then
      discard_webui_transaction || status=1
    fi
  fi
  exit "$status"
}

publish_nginx_config() {
  local target=/etc/nginx/sites-available/miningcore-webui
  local enabled=/etc/nginx/sites-enabled/miningcore-webui
  local candidate candidate_link

  validate_root_owned_directory /etc
  validate_root_owned_directory /etc/nginx
  validate_root_owned_directory /etc/nginx/sites-available
  validate_root_owned_directory /etc/nginx/sites-enabled
  if [[ -L "$target" ]] || { [[ -e "$target" ]] && [[ ! -f "$target" ]]; }; then
    echo "$target must be a regular file or absent" >&2
    exit 1
  fi
  if [[ -e "$enabled" ]] && [[ ! -L "$enabled" ]]; then
    echo "$enabled must be a symlink or absent" >&2
    exit 1
  fi

  candidate="$(mktemp -p /etc/nginx/sites-available .miningcore-webui.XXXXXX)"
  candidate_link="/etc/nginx/sites-enabled/.miningcore-webui-candidate.$$"
  if ! cat > "$candidate"; then
    rm -f -- "$candidate"
    return 1
  fi
  chown root:root "$candidate"
  chmod 0644 "$candidate"

  ln -s -- "$candidate" "$candidate_link"
  if ! nginx -t; then
    rm -f -- "$candidate_link" "$candidate"
    return 1
  fi
  rm -f -- "$candidate_link"

  publish_managed_file "$candidate" "$target"
  candidate_link="/etc/nginx/sites-enabled/.miningcore-webui.publish.$$"
  ln -s -- "$target" "$candidate_link"
  mv -fT -- "$candidate_link" "$enabled"
  sync -f -- /etc/nginx/sites-enabled
  if ! nginx -t; then
    return 1
  fi
  if ! systemctl reload nginx; then
    return 1
  fi
}

publish_existing_tls_or_http_challenge() {
  local current=/etc/nginx/sites-available/miningcore-webui
  if [[ -f "$current" ]] && grep -Eq '(^|[[:space:]])listen[[:space:]].*443|ssl_certificate' "$current" &&
     [[ ! -e "/etc/letsencrypt/live/$DOMAIN/fullchain.pem" ||
        ! -e "/etc/letsencrypt/live/$DOMAIN/privkey.pem" ]]; then
    echo "Refusing to replace an existing TLS site with an HTTP-only challenge configuration" >&2
    return 1
  fi
  if [[ -e "/etc/letsencrypt/live/$DOMAIN/fullchain.pem" &&
        -e "/etc/letsencrypt/live/$DOMAIN/privkey.pem" ]]; then
    publish_nginx_config <<NGINX
server {
    listen 80;
    listen [::]:80;
    server_name $DOMAIN;
    location /.well-known/acme-challenge/ { root $WEBROOT; }
    location / { return 301 https://\$host\$request_uri; }
}
server {
    listen 443 ssl http2;
    listen [::]:443 ssl http2;
    server_name $DOMAIN;
    root $WEBROOT;
    index index.html;
    ssl_certificate /etc/letsencrypt/live/$DOMAIN/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/$DOMAIN/privkey.pem;
    location ~* ^/api/admin(?:/|$) { return 404; }
    location /api/ {
        proxy_pass $API_UPSTREAM;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
    }
    location / { try_files \$uri \$uri/ /index.html; }
}
NGINX
  else
    publish_nginx_config <<NGINX
server {
    listen 80;
    listen [::]:80;
    server_name $DOMAIN;
    root $WEBROOT;
    location /.well-known/acme-challenge/ { root $WEBROOT; }
    location ~* ^/api/admin(?:/|$) { return 404; }
    location /api/ { proxy_pass $API_UPSTREAM; }
    location / { try_files \$uri \$uri/ /index.html; }
}
NGINX
  fi
}

require_exact_ubuntu_24_04
WEBUI_ACTION="${1:-install}"
case "$WEBUI_ACTION" in
  --commit|--rollback)
    [[ "$#" == 1 ]] || { echo "$WEBUI_ACTION accepts no additional arguments" >&2; exit 2; }
    [[ "${WEBUI_TRANSACTION_OWNER:-}" == parent &&
       -n "${WEBUI_TRANSACTION_DIR:-}" &&
       "$WEBUI_TRANSACTION_DIR" == /var/lib/aalnase-pool-installer/transaction/webui &&
       -d "$WEBUI_TRANSACTION_DIR" && ! -L "$WEBUI_TRANSACTION_DIR" &&
       "$(stat -c '%u:%a' -- "$WEBUI_TRANSACTION_DIR")" == 0:700 ]] || {
      echo "Refusing invalid parent WebUI transaction directory" >&2
      exit 1
    }
    prepare_webui_recovery_settings
    if [[ "$WEBUI_ACTION" == --commit ]]; then
      commit_webui_transaction
    else
      rollback_webui_transaction
    fi
    exit 0
    ;;
  --recover)
    [[ "$#" == 1 ]] || { echo "--recover accepts no additional arguments" >&2; exit 2; }
    [[ "${WEBUI_TRANSACTION_OWNER:-self}" == self ]] || {
      echo "Standalone WebUI recovery cannot use a parent transaction owner" >&2
      exit 1
    }
    if [[ -L "$WEBUI_TRANSACTION_ROOT" || ! -d "$WEBUI_TRANSACTION_ROOT" ||
          "$(stat -c '%u:%a' -- "$WEBUI_TRANSACTION_ROOT")" != 0:700 ]]; then
      echo "No safe standalone WebUI transaction root exists" >&2
      exit 1
    fi
    if [[ -e "$WEBUI_TRANSACTION_ROOT/.transaction-cleanup" ||
          -L "$WEBUI_TRANSACTION_ROOT/.transaction-cleanup" ]]; then
      cleanup_discarded_webui_transaction
      echo "WebUI recovery had already reached its durable completion point" >&2
      exit 0
    fi
    WEBUI_TRANSACTION_DIR="$WEBUI_TRANSACTION_ROOT/transaction"
    [[ -d "$WEBUI_TRANSACTION_DIR" && ! -L "$WEBUI_TRANSACTION_DIR" &&
       "$(stat -c '%u:%a' -- "$WEBUI_TRANSACTION_DIR")" == 0:700 ]] || {
      echo "No safe standalone WebUI transaction exists" >&2
      exit 1
    }
    WEBUI_TRANSACTION_OWNER=self
    prepare_webui_recovery_settings
    rollback_webui_transaction
    echo "Standalone WebUI recovery completed" >&2
    exit 0
    ;;
  --prepare)
    [[ "${WEBUI_TRANSACTION_OWNER:-}" == parent ]] || {
      echo "--prepare is reserved for the parent installer transaction" >&2
      exit 1
    }
    ;;
  install) ;;
  *) echo "Usage: $0 [--prepare|--commit|--rollback|--recover]" >&2; exit 2 ;;
esac

validate_webui_settings
validate_webui_path_security

require_exact_package() {
  local package="$1" expected="$2" actual
  actual="$(dpkg-query -W -f='${Version}' "$package" 2>/dev/null || true)"
  if [[ "$actual" != "$expected" ]]; then
    echo "$package must be exactly $expected (found ${actual:-not installed}); install it through install-ubuntu-24.04.sh" >&2
    exit 1
  fi
}

require_exact_package nginx 1.24.0-2ubuntu7.15
require_exact_package certbot 2.9.0-1
require_exact_package ca-certificates 20260601~24.04.1
require_exact_package curl 8.5.0-2ubuntu10.11
trap webui_exit_handler EXIT
begin_nginx_transaction
install -d -o root -g root -m 0755 /var/www
validate_webui_path_security
install -d -o root -g root -m 0755 "$WEBROOT" "$WEBROOT/assets"
validate_webui_path_security

logo_tmp="$(mktemp -p "$WEBROOT/assets" .mflex.png.XXXXXX)"
index_tmp="$(mktemp -p "$WEBROOT" .index.html.XXXXXX)"
cleanup_webui_temps() {
  rm -f -- "${logo_tmp:-}" "${index_tmp:-}"
}
chmod 0644 "$logo_tmp" "$index_tmp"
if curl -fsSL --max-filesize 5242880 -o "$logo_tmp" -- "$LOGO_URL" && validate_png "$logo_tmp"; then
  chown root:root "$logo_tmp"
  chmod 0644 "$logo_tmp"
  publish_managed_file "$logo_tmp" "$WEBROOT/assets/mflex.png"
  logo_tmp=""
else
  rm -f -- "$logo_tmp"
  logo_tmp=""
fi

cat > "$index_tmp" <<'HTML'
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>__WEBUI_DOMAIN__ | MFLEX SOLO Pool</title><meta name="description" content="MFLEX SOLO mining pool with live Miningcore statistics."><style>
:root{color-scheme:dark;--bg:#07111f;--card:#111f39;--line:#263b5d;--text:#edf5ff;--muted:#a9b9d4;--accent:#34d399;--accent2:#60a5fa;--warn:#fbbf24}*{box-sizing:border-box}body{margin:0;font-family:Inter,ui-sans-serif,system-ui,-apple-system,Segoe UI,Roboto,Arial,sans-serif;background:radial-gradient(circle at top left,#18345e 0,#07111f 36%,#030711 100%);color:var(--text)}a{color:var(--accent2);text-decoration:none}.wrap{width:min(1180px,calc(100% - 32px));margin:auto}.hero{padding:38px 0 24px}.brand{display:flex;gap:14px;align-items:center}.brand img{width:54px;height:54px;border-radius:15px;background:#fff1;padding:6px}.pill{display:inline-flex;gap:8px;align-items:center;border:1px solid var(--line);background:#ffffff0a;color:var(--muted);padding:7px 11px;border-radius:999px;font-size:13px}.dot{width:8px;height:8px;border-radius:50%;background:var(--warn)}.dot.ok{background:var(--accent)}h1{font-size:clamp(34px,6vw,70px);line-height:.95;margin:24px 0 16px;letter-spacing:-.06em}.lead{font-size:clamp(17px,2vw,22px);line-height:1.55;color:var(--muted);max-width:840px}.actions{display:flex;flex-wrap:wrap;gap:12px;margin:25px 0}.btn{display:inline-flex;align-items:center;justify-content:center;gap:10px;border:1px solid var(--line);background:#ffffff10;color:var(--text);padding:13px 17px;border-radius:14px;font-weight:750;box-shadow:0 12px 35px #0005}.btn.primary{background:linear-gradient(135deg,var(--accent),#22c55e);color:#03130b}.grid{display:grid;grid-template-columns:repeat(4,1fr);gap:14px;margin:22px 0}.card{border:1px solid var(--line);background:linear-gradient(180deg,#132646cc,#0d1a31cc);border-radius:22px;padding:18px;box-shadow:0 18px 60px #0006}.card h3{margin:0 0 7px;font-size:14px;color:var(--muted);font-weight:650}.metric{font-size:26px;font-weight:850;letter-spacing:-.03em;overflow-wrap:anywhere}.muted{color:var(--muted)}.section{padding:18px 0}.section h2{font-size:30px;margin:0 0 14px;letter-spacing:-.035em}.two{display:grid;grid-template-columns:1.25fr .75fr;gap:16px}.code{font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,monospace;background:#020713;border:1px solid var(--line);padding:14px;border-radius:14px;overflow:auto;color:#d9f99d}.table{width:100%;border-collapse:collapse}.table th,.table td{border-bottom:1px solid var(--line);text-align:left;padding:11px 8px}.table th{color:var(--muted);font-size:12px;text-transform:uppercase;letter-spacing:.08em}.faq details{border:1px solid var(--line);border-radius:16px;padding:14px 16px;background:#ffffff08;margin:10px 0}.faq summary{font-weight:750;cursor:pointer}.support-fab{position:fixed;right:20px;bottom:20px;z-index:20;border:0;border-radius:999px;padding:15px 18px;background:linear-gradient(135deg,var(--accent2),var(--accent));color:#02111d;font-weight:850;box-shadow:0 18px 55px #0009;cursor:pointer}.drawer{position:fixed;right:18px;bottom:78px;width:min(390px,calc(100vw - 36px));background:#081427;border:1px solid var(--line);border-radius:24px;padding:18px;box-shadow:0 24px 80px #000d;z-index:30;display:none}.drawer.open{display:block}.x{float:right;background:#ffffff12;color:var(--text);border:1px solid var(--line);border-radius:10px;padding:5px 9px;cursor:pointer}.links{display:grid;gap:10px;margin-top:14px}.links a{display:block;padding:12px;border-radius:14px;background:#ffffff0c;border:1px solid var(--line);font-weight:750}@media(max-width:860px){.grid{grid-template-columns:repeat(2,1fr)}.two{grid-template-columns:1fr}}@media(max-width:520px){.grid{grid-template-columns:1fr}.actions .btn{width:100%}}
</style></head><body><main class="wrap"><section class="hero"><div class="brand"><img src="/assets/mflex.png" alt="MFLEX"><div><div class="pill"><span id="statusDot" class="dot"></span><span id="statusText">Checking pool API…</span></div><h2>__WEBUI_DOMAIN__</h2></div></div><h1>MFLEX SOLO Mining Pool</h1><p class="lead">Public Multiflex Coin pool on Ubuntu 24.04, Miningcore, PostgreSQL 18 and systemd. API is proxied through HTTPS; wallet RPC remains private.</p><div class="actions"><a class="btn primary" href="#connect">Connect miner</a><a class="btn" href="#stats">Live stats</a><button class="btn" onclick="openSupport()">Support</button></div></section><section id="stats" class="grid"><div class="card"><h3>Pool Hashrate</h3><div class="metric" id="poolHashrate">—</div></div><div class="card"><h3>Connected Miners</h3><div class="metric" id="miners">—</div></div><div class="card"><h3>Network Height</h3><div class="metric" id="height">—</div></div><div class="card"><h3>Payout Scheme</h3><div class="metric" id="scheme">SOLO</div></div></section><section class="section two"><div class="card" id="connect"><h2>Connection settings</h2><p class="muted">Use your MFLEX wallet address as worker username. Password can be anything, for example <b>x</b>.</p><div class="code">URL: stratum+tcp://__WEBUI_DOMAIN__:__STRATUM_PORT__<br>Username: YOUR_MFLEX_WALLET_ADDRESS<br>Password: x<br>Algorithm: Sha256D<br>Mode: SOLO</div></div><div class="card"><h2>Security surface</h2><p class="muted">Open externally: HTTPS, HTTP, Stratum and MFLEX P2P. Miningcore API is available only through <code>/api/</code>; MFLEX RPC is localhost-only.</p></div></section><section class="section two"><div class="card"><h2>Recent blocks</h2><table class="table"><thead><tr><th>Height</th><th>Status</th><th>Found / Berlin Time</th></tr></thead><tbody id="blocks"><tr><td colspan="3" class="muted">Loading…</td></tr></tbody></table></div><div class="card"><h2>Recent payments</h2><table class="table"><thead><tr><th>Amount</th><th>Time</th></tr></thead><tbody id="payments"><tr><td colspan="2" class="muted">Loading…</td></tr></tbody></table></div></section><section class="section faq" id="faq"><div class="card"><h2>MFLEX SOLO Pool FAQ</h2><details open><summary>What does SOLO mean?</summary><p class="muted">A valid block found by your miner is paid to your miner address, minus configured pool fees. There is no PPLNS share-splitting between unrelated miners.</p></details><details><summary>How do I connect?</summary><p class="muted">Point your miner to the Stratum URL above and use your MFLEX wallet address as the username.</p></details><details><summary>Why Berlin time?</summary><p class="muted">Miningcore stores API timestamps in UTC. The WebUI formats public times for Europe/Berlin.</p></details></div></section></main><button class="support-fab" onclick="openSupport()">Support</button><aside id="support" class="drawer"><button class="x" onclick="closeSupport()">×</button><h3>Support</h3><p class="muted">Need help connecting a miner or checking payouts?</p><div class="links"><a href="https://t.me/multiflexcoin" target="_blank" rel="noopener noreferrer">Telegram: @multiflexcoin</a><a href="https://t.me/go_poolmining" target="_blank" rel="noopener noreferrer">Telegram: @go_poolmining</a><a href="#faq" onclick="closeSupport()">Open FAQ</a><a href="#connect" onclick="closeSupport()">Connection settings</a></div></aside><script>
const API='/api/',pool='__POOL_ID__';const fmtHash=n=>{if(!n&&n!==0)return'—';const u=['H/s','KH/s','MH/s','GH/s','TH/s','PH/s'];let i=0;while(n>=1000&&i<u.length-1){n/=1000;i++}return `${n.toFixed(n>=100?0:n>=10?1:2)} ${u[i]}`};const berlin=s=>s?new Intl.DateTimeFormat('de-DE',{dateStyle:'short',timeStyle:'medium',timeZone:'Europe/Berlin',timeZoneName:'short'}).format(new Date(s)):'—';function openSupport(){document.getElementById('support').classList.add('open')}function closeSupport(){document.getElementById('support').classList.remove('open')}async function json(path){const r=await fetch(API+path,{cache:'no-store'});if(!r.ok)throw new Error(path+' '+r.status);return r.json()}async function refresh(){try{const pools=await json('pools');const p=(pools.pools||[]).find(x=>x.id===pool)||{};document.getElementById('statusDot').classList.add('ok');document.getElementById('statusText').textContent='Pool API online';document.getElementById('poolHashrate').textContent=fmtHash(p.poolStats?.poolHashrate||0);document.getElementById('miners').textContent=p.poolStats?.connectedMiners??'—';document.getElementById('height').textContent=(p.networkStats?.blockHeight||p.poolStats?.blockHeight||'—').toLocaleString?.()||'—';document.getElementById('scheme').textContent=p.paymentProcessing?.payoutScheme||p.payoutScheme||'SOLO'}catch(e){document.getElementById('statusText').textContent='Pool API not ready';console.warn(e)}try{const b=await json(`pools/${pool}/blocks?page=0&pageSize=8`);const rows=(b||[]).map(x=>`<tr><td>${x.blockHeight??x.height??'—'}</td><td>${x.status??'—'}</td><td>${berlin(x.created)}</td></tr>`).join('');document.getElementById('blocks').innerHTML=rows||'<tr><td colspan="3" class="muted">No blocks yet.</td></tr>'}catch(e){document.getElementById('blocks').innerHTML='<tr><td colspan="3" class="muted">No blocks yet.</td></tr>'}try{const p=await json(`pools/${pool}/payments?page=0&pageSize=6`);const rows=(p||[]).map(x=>`<tr><td>${x.amount??'—'} MFLEX</td><td>${berlin(x.created)}</td></tr>`).join('');document.getElementById('payments').innerHTML=rows||'<tr><td colspan="2" class="muted">No payments yet.</td></tr>'}catch(e){document.getElementById('payments').innerHTML='<tr><td colspan="2" class="muted">No payments yet.</td></tr>'}}refresh();setInterval(refresh,30000);
</script></body></html>
HTML

export WEBUI_DOMAIN="$DOMAIN" MININGCORE_POOL_ID="$POOL_ID" MININGCORE_POOL_PORT="$STRATUM_PORT"
python3 - "$index_tmp" <<'PY'
import os
import pathlib
import sys

path = pathlib.Path(sys.argv[1])
html = path.read_text(encoding='utf-8')
replacements = {
    '__WEBUI_DOMAIN__': os.environ['WEBUI_DOMAIN'],
    '__POOL_ID__': os.environ['MININGCORE_POOL_ID'],
    '__STRATUM_PORT__': os.environ['MININGCORE_POOL_PORT'],
}
for marker, value in replacements.items():
    html = html.replace(marker, value)
path.write_text(html, encoding='utf-8')
PY
chown root:root "$index_tmp"
chmod 0644 "$index_tmp"
publish_managed_file "$index_tmp" "$WEBROOT/index.html"
index_tmp=""
cleanup_webui_temps

systemctl enable --now nginx
publish_existing_tls_or_http_challenge

if [[ "${WEBUI_ENABLE_HTTPS:-true}" == "true" ]]; then
  if [[ ! -e "/etc/letsencrypt/live/$DOMAIN/fullchain.pem" ]]; then
    certbot certonly --webroot -w "$WEBROOT" -d "$DOMAIN" --email "$EMAIL" --agree-tos --non-interactive --no-eff-email
  fi
  publish_nginx_config <<NGINX
server {
    listen 80;
    listen [::]:80;
    server_name $DOMAIN;
    location /.well-known/acme-challenge/ { root $WEBROOT; }
    location / { return 301 https://\$host\$request_uri; }
}
server {
    listen 443 ssl http2;
    listen [::]:443 ssl http2;
    server_name $DOMAIN;
    root $WEBROOT;
    index index.html;
    ssl_certificate /etc/letsencrypt/live/$DOMAIN/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/$DOMAIN/privkey.pem;
    add_header X-Content-Type-Options nosniff always;
    add_header Referrer-Policy strict-origin-when-cross-origin always;
    location ~* ^/api/admin(?:/|$) { return 404; }
    location /api/ {
        proxy_pass $API_UPSTREAM;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
    }
    location / { try_files \$uri \$uri/ /index.html; }
}
NGINX
  install -d -o root -g root -m 0755 /etc/letsencrypt/renewal-hooks/deploy
  hook_tmp="$(mktemp -p /etc/letsencrypt/renewal-hooks/deploy .reload-nginx.XXXXXX)"
  cat > "$hook_tmp" <<'HOOK'
#!/usr/bin/env bash
set -euo pipefail
nginx -t && systemctl reload nginx
HOOK
  chown root:root "$hook_tmp"
  chmod 0755 "$hook_tmp"
  publish_managed_file "$hook_tmp" /etc/letsencrypt/renewal-hooks/deploy/reload-nginx
  hook_tmp=""
  systemctl enable --now certbot.timer >/dev/null
fi
# Parent commit must never outrun WebUI persistence. This barrier covers newly
# created WebRoot/certbot ancestors and systemd enablement symlinks in addition
# to the managed files and journal entries that are fsynced individually.
sync
if [[ "${WEBUI_TRANSACTION_OWNER:-self}" == parent ]]; then
  NGINX_TRANSACTION_ACTIVE=false
else
  commit_nginx_transaction
fi
echo "WebUI ready: ${WEBUI_ENABLE_HTTPS:-true}://${DOMAIN}/"
