#!/usr/bin/env bash
set -Eeuo pipefail

# Bare-metal installer for Aalnase Miningcore on Ubuntu 24.04.
# Installs:
#   - .NET 10 build/runtime dependencies
#   - PostgreSQL 18 and Miningcore schema/user
#   - Miningcore under /opt/miningcore with systemd service
#   - Multiflex Core from https://github.com/Aalnase/multiflexcoin under /opt/multiflexcoin
#
# Usage:
#   SOURCE_DIGEST="$(python3 -B contrib/install/canonical-source-v2.py . --digest-only)"
#   sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" ./contrib/install/install-ubuntu-24.04.sh
#   sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=home ./contrib/install/install-ubuntu-24.04.sh
#   sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=public MFLEX_POOL_ADDRESS=M... ./contrib/install/install-ubuntu-24.04.sh
#   sudo EXPECTED_UPGRADE_SOURCE_SHA256=<canonical-sha256> EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256=<source-archive-sha256> EXPECTED_UPGRADE_SOURCE_HEAD=<git-head> \
#     EXPECTED_UPGRADE_MANIFEST_SHA256=<payload-manifest-sha256> EXPECTED_UPGRADE_CONFIG_SHA256=<live-config-sha256> \
#     ./contrib/install/install-ubuntu-24.04.sh --upgrade-miningcore /root/reviewed-release

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
POSTGRES_VERSION=18.4-1.pgdg24.04+1
INSTALL_TRANSACTION_ROOT=/var/lib/aalnase-pool-installer
INSTALL_TRANSACTION_DIR="$INSTALL_TRANSACTION_ROOT/transaction"
INSTALL_COMMITTED_DIR="$INSTALL_TRANSACTION_ROOT/committed"
INSTALL_START_PENDING="$INSTALL_TRANSACTION_ROOT/start-pending"
readonly UPGRADE_HEALTH_PAYOUT_CYCLE_TIMEOUT_SECONDS=900
readonly RELEASE_ALLOWED_SIGNERS=/etc/aalnase-pool-installer/release-allowed-signers
readonly RELEASE_SIGNER_IDENTITY=mflex-release
readonly RELEASE_SIGNATURE_NAMESPACE=mflex-miningcore-release
SERVICE_DIRECTORY_PATHS=(
  /opt/miningcore-releases
  /opt/multiflexcoin-releases
  /etc/miningcore
  /var/log/miningcore
  /var/lib/miningcore
  /etc/multiflexcoin
  /var/lib/multiflexcoin
  /etc/systemd/system/miningcore.service.d
  /etc/systemd/system/multiflexd.service.d
  /etc/systemd/system/aalnase-pool-maintenance.timer.d
)

# A caller may have exported these. Keep credentials out of restore/build/tool
# subprocesses until the one configuration-rendering invocation that needs them.
export -n MININGCORE_DB_USER MININGCORE_DB_PASSWORD MFLEX_RPC_PASSWORD

require_root() {
  if [[ "${EUID}" -ne 0 ]]; then
    echo "Run this installer as root, for example: sudo $0" >&2
    exit 1
  fi
}

require_exact_ubuntu_24_04() {
  . /etc/os-release
  if [[ "${ID:-}" != "ubuntu" || "${VERSION_ID:-}" != "24.04" ]]; then
    echo "This installer requires exactly Ubuntu 24.04. Detected: ${PRETTY_NAME:-unknown}" >&2
    exit 1
  fi
}

require_amd64() {
  local machine package_arch
  machine="$(uname -m)"
  package_arch="$(dpkg --print-architecture)"
  if [[ "$machine" != x86_64 || "$package_arch" != amd64 ]]; then
    echo "This installer requires Ubuntu 24.04 on x86-64/amd64 because the pinned Blake3 runtime asset is linux-x64 (detected uname=$machine, dpkg=$package_arch)" >&2
    exit 1
  fi
}

require_exact_package() {
  local package="$1" expected="$2" actual
  actual="$(dpkg-query -W -f='${Version}' "$package" 2>/dev/null || true)"
  if [[ "$actual" != "$expected" ]]; then
    echo "$package must already be installed at exactly $expected (found ${actual:-not installed}); mutable apt repositories are not consumed by this installer" >&2
    return 1
  fi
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
  if [[ "$(stat -c '%d' -- "$candidate")" != "$(stat -c '%d' -- "${target%/*}")" ]]; then
    echo "Managed-file candidate must be on the target filesystem: $target" >&2
    return 1
  fi
  sync -f -- "$candidate"
  mv -fT -- "$candidate" "$target"
  sync -f -- "$parent"
}

render_managed_file() {
  local target="$1" owner="$2" group="$3" mode="$4" candidate
  candidate="$(mktemp -p "${target%/*}" ".${target##*/}.XXXXXX")"
  if ! cat > "$candidate"; then
    rm -f -- "$candidate"
    return 1
  fi
  chown "$owner:$group" "$candidate"
  chmod "$mode" "$candidate"
  publish_managed_file "$candidate" "$target"
}

copy_managed_file() {
  local source="$1" target="$2" owner="$3" group="$4" mode="$5" candidate
  candidate="$(mktemp -p "${target%/*}" ".${target##*/}.XXXXXX")"
  cp -- "$source" "$candidate"
  chown "$owner:$group" "$candidate"
  chmod "$mode" "$candidate"
  publish_managed_file "$candidate" "$target"
}

sync_tree_durable() {
  local root="$1" directory
  [[ -d "$root" && ! -L "$root" ]] || {
    echo "Cannot durably sync unsafe tree: $root" >&2
    return 1
  }
  find "$root" -xdev -type f -exec sync -f -- {} +
  while IFS= read -r -d '' directory; do
    sync -f -- "$directory"
  done < <(find "$root" -xdev -depth -type d -print0)
}

random_secret() {
  python3 -c 'import secrets; print(secrets.token_hex(16))'
}

ask_pool_mode() {
  if [[ -n "${POOL_MODE:-}" ]]; then
    case "${POOL_MODE}" in
      public|home) return ;;
      *) echo "POOL_MODE must be 'public' or 'home'" >&2; exit 1 ;;
    esac
  fi

  echo "Select installation profile:"
  echo "  1) public  - public internet pool, API can bind publicly, payments enabled"
  echo "  2) home    - home/LAN pool, conservative defaults, API localhost only"
  read -r -p "Profile [home]: " choice
  case "${choice:-2}" in
    1|public|Public|PUBLIC) POOL_MODE="public" ;;
    *) POOL_MODE="home" ;;
  esac
  export POOL_MODE
}


ask_webui_settings() {
  # Frontend installation is optional in this bare-metal script. When enabled,
  # collect the public domain and Let's Encrypt email up front so HTTPS can be
  # issued non-interactively and static WebUI files can be branded correctly.
  INSTALL_WEBUI="${INSTALL_WEBUI:-false}"
  WEBUI_ENABLE_HTTPS="${WEBUI_ENABLE_HTTPS:-true}"

  case "${INSTALL_WEBUI}" in
    true|false) ;;
    *) echo "INSTALL_WEBUI must be 'true' or 'false'" >&2; exit 1 ;;
  esac
  case "${WEBUI_ENABLE_HTTPS}" in
    true|false) ;;
    *) echo "WEBUI_ENABLE_HTTPS must be 'true' or 'false'" >&2; exit 1 ;;
  esac

  if [[ "${INSTALL_WEBUI}" != "true" ]]; then
    export INSTALL_WEBUI WEBUI_ENABLE_HTTPS
    return 0
  fi

  if [[ -z "${WEBUI_DOMAIN:-}" ]]; then
    read -r -p "WebUI domain/subdomain (for example test.go-poolmining.com): " WEBUI_DOMAIN
  fi
  if [[ -z "${WEBUI_DOMAIN:-}" ]]; then
    echo "WEBUI_DOMAIN is required when INSTALL_WEBUI=true" >&2
    exit 1
  fi
  if (( ${#WEBUI_DOMAIN} > 253 )) ||
     [[ ! "$WEBUI_DOMAIN" =~ ^([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,63}$ ]]; then
    echo "WEBUI_DOMAIN must be a valid DNS hostname" >&2
    exit 1
  fi

  if [[ "${WEBUI_ENABLE_HTTPS}" == "true" && -z "${LETSENCRYPT_EMAIL:-}" ]]; then
    read -r -p "Let's Encrypt email for ${WEBUI_DOMAIN}: " LETSENCRYPT_EMAIL
  fi
  if [[ "${WEBUI_ENABLE_HTTPS}" == "true" && -z "${LETSENCRYPT_EMAIL:-}" ]]; then
    echo "LETSENCRYPT_EMAIL is required when WEBUI_ENABLE_HTTPS=true" >&2
    exit 1
  fi
  if [[ "${WEBUI_ENABLE_HTTPS}" == "true" &&
        ! "${LETSENCRYPT_EMAIL}" =~ ^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,63}$ ]]; then
    echo "LETSENCRYPT_EMAIL must be a valid email address" >&2
    exit 1
  fi

  export INSTALL_WEBUI WEBUI_ENABLE_HTTPS WEBUI_DOMAIN LETSENCRYPT_EMAIL
}

validate_decimal_setting() {
  local name="$1"
  local value="$2"
  local minimum="$3"
  local maximum="$4"

  if [[ ! "$value" =~ ^[0-9]{1,6}$ ]] ||
     (( 10#$value < minimum || 10#$value > maximum )); then
    echo "$name must be a decimal integer between $minimum and $maximum" >&2
    exit 1
  fi
}

validate_port_setting() {
  local name="$1"
  local value="$2"

  validate_decimal_setting "$name" "$value" 1 65535
}

validate_config_atom() {
  local name="$1"
  local value="$2"
  local pattern="$3"
  local minimum_length="$4"
  local maximum_length="$5"

  if (( ${#value} < minimum_length || ${#value} > maximum_length )) ||
     [[ ! "$value" =~ $pattern ]]; then
    echo "$name contains invalid characters or has an invalid length" >&2
    exit 1
  fi
}

validate_multiflex_source_settings() {
  local repo_url="$1"
  local commit="$2"

  if [[ ! "$repo_url" =~ ^https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(\.git)?$ ]]; then
    echo "MFLEX_REPO_URL must be an HTTPS GitHub repository URL" >&2
    exit 1
  fi
  if [[ ! "$commit" =~ ^[0-9a-f]{40}$ ]]; then
    echo "MFLEX_COMMIT must be a lowercase full Git commit hash" >&2
    exit 1
  fi
}

validate_multiflex_source_path() {
  local src_dir="$1"
  local path owner mode resolved unsafe_entry

  # The checkout is consumed by root-owned build tools. Refuse redirectable or
  # attacker-writable ancestors before trusting an existing checkout.
  for path in /usr /usr/local /usr/local/src; do
    if [[ -L "$path" || ! -d "$path" ]]; then
      echo "Unsafe Multiflex source ancestor: $path" >&2
      exit 1
    fi
    owner="$(stat -c '%u' -- "$path")"
    mode="$(stat -c '%a' -- "$path")"
    if [[ "$owner" != "0" || ! "$mode" =~ ^[0-7]{3,4}$ ]] ||
       (( (8#$mode & 8#022) != 0 )); then
      echo "Multiflex source ancestors must be root-owned and not group/world-writable: $path" >&2
      exit 1
    fi
  done

  if [[ -L "$src_dir" ]]; then
    echo "MFLEX_SOURCE_DIR must not be a symbolic link" >&2
    exit 1
  fi
  if [[ -e "$src_dir" && ! -d "$src_dir" ]]; then
    echo "MFLEX_SOURCE_DIR must be a directory" >&2
    exit 1
  fi
  if [[ -d "$src_dir" ]]; then
    resolved="$(realpath -e -- "$src_dir")"
    if [[ "$resolved" != "$src_dir" ]]; then
      echo "MFLEX_SOURCE_DIR must resolve to its exact configured path" >&2
      exit 1
    fi

    # Existing checkouts may otherwise inject Make/CMake input into a root build.
    # Symlinks are ownership-checked but their conventional 0777 lstat mode is ignored.
    unsafe_entry="$(find "$src_dir"/. -xdev \
      \( ! -user root -o \( \( -type f -o -type d \) -perm /022 \) \) \
      -print -quit)"
    if [[ -n "$unsafe_entry" ]]; then
      echo "MFLEX_SOURCE_DIR contains a non-root-owned or writable entry: $unsafe_entry" >&2
      exit 1
    fi
  fi
}

validate_multiflex_config_settings() {
  validate_port_setting MFLEX_RPC_PORT "$1"
  validate_port_setting MFLEX_P2P_PORT "$2"
  validate_port_setting MFLEX_ZMQ_BLOCK_PORT "$3"
  validate_port_setting MFLEX_ZMQ_TX_PORT "$4"
  validate_config_atom MFLEX_RPC_USER "$5" '^[A-Za-z0-9_.-]+$' 1 64
  validate_config_atom MFLEX_RPC_PASSWORD "$6" '^[A-Za-z0-9_./+%:@=-]+$' 16 128
  validate_config_atom MFLEX_POOL_WALLET_NAME "$7" '^[A-Za-z0-9_.-]+$' 1 64

  if [[ "$1" == "$2" || "$1" == "$3" || "$1" == "$4" ||
        "$2" == "$3" || "$2" == "$4" || "$3" == "$4" ]]; then
    echo "MFLEX daemon ports must be distinct" >&2
    exit 1
  fi
}

validate_install_settings() {
  local actual_source_sha256

  MFLEX_RPC_WAIT_SECONDS="${MFLEX_RPC_WAIT_SECONDS:-300}"
  MFLEX_SYNC_WAIT_SECONDS="${MFLEX_SYNC_WAIT_SECONDS:-600}"
  POOL_RETENTION_DAYS="${POOL_RETENTION_DAYS:-30}"
  MININGCORE_DB_NAME="${MININGCORE_DB_NAME:-miningcore}"
  MININGCORE_POOL_PORT="${MININGCORE_POOL_PORT:-3333}"
  MININGCORE_SOURCE_SHA256="${MININGCORE_SOURCE_SHA256:?Set MININGCORE_SOURCE_SHA256 to the reviewed canonical source digest}"

  validate_decimal_setting MFLEX_RPC_WAIT_SECONDS "$MFLEX_RPC_WAIT_SECONDS" 1 86400
  validate_decimal_setting MFLEX_SYNC_WAIT_SECONDS "$MFLEX_SYNC_WAIT_SECONDS" 1 86400
  validate_decimal_setting POOL_RETENTION_DAYS "$POOL_RETENTION_DAYS" 1 3650
  validate_port_setting MININGCORE_POOL_PORT "$MININGCORE_POOL_PORT"
  if [[ ! "$MININGCORE_SOURCE_SHA256" =~ ^[0-9a-f]{64}$ ]]; then
    echo "MININGCORE_SOURCE_SHA256 must be a lowercase SHA-256 digest" >&2
    exit 1
  fi
  actual_source_sha256="$(canonical_miningcore_source_sha256)"
  if [[ "$actual_source_sha256" != "$MININGCORE_SOURCE_SHA256" ]]; then
    echo "Miningcore source does not match reviewed canonical digest: expected $MININGCORE_SOURCE_SHA256, found $actual_source_sha256" >&2
    exit 1
  fi
  if [[ ! "$MININGCORE_DB_NAME" =~ ^[A-Za-z_][A-Za-z0-9_-]{0,62}$ ]]; then
    echo "MININGCORE_DB_NAME contains invalid characters" >&2
    exit 1
  fi
  if [[ -z "${MFLEX_POOL_ADDRESS:-}" ||
        "${MFLEX_POOL_ADDRESS}" == "YOUR_MFLEX_POOL_WALLET_ADDRESS" ]]; then
    echo "MFLEX_POOL_ADDRESS is required; provision and load the pool wallet before installation" >&2
    exit 1
  fi
  validate_config_atom MFLEX_POOL_ADDRESS "$MFLEX_POOL_ADDRESS" '^[A-Za-z0-9]+$' 20 128

  export MFLEX_RPC_WAIT_SECONDS MFLEX_SYNC_WAIT_SECONDS POOL_RETENTION_DAYS MININGCORE_DB_NAME MININGCORE_POOL_PORT
}

install_base_packages() {
  local specification package expected
  local -a required=(
    ca-certificates=20260601~24.04.1 curl=8.5.0-2ubuntu10.11 gnupg=2.4.4-2ubuntu17.4
    lsb-release=12.0-2 git=1:2.43.0-1ubuntu7.3 sudo=1.9.15p5-3ubuntu5.24.04.2
    jq=1.7.1-3ubuntu0.24.04.2 logrotate=3.21.0-2build1 ufw=0.36.2-6
    fail2ban=1.0.2-3ubuntu0.1 acl=2.3.2-1build1 attr=1:2.5.2-1build1
    iptables=1.8.10-3ubuntu2 tar=1.35+dfsg-3build1
    dotnet-sdk-10.0=10.0.110-0ubuntu1~24.04.1 aspnetcore-runtime-10.0=10.0.10-0ubuntu1~24.04.1
    build-essential=12.10ubuntu1 cmake=3.28.3-1build7 ninja-build=1.11.1-2
    pkg-config=1.8.1-2build1 python3=3.12.3-0ubuntu2.1 gperf=3.1-1build1
    bison=2:3.8.2+dfsg-1build2 flex=2.6.4-8.2build1 automake=1:1.16.5-1.3ubuntu1
    libtool=2.4.7-7build1 gettext=0.21-14ubuntu2 zip=3.0-13ubuntu0.2
    unzip=6.0-28ubuntu4.1 clang=1:18.0-59~exp2 libssl-dev=3.0.13-0ubuntu3.12
    libboost-all-dev=1.83.0.1ubuntu2 libsodium-dev=1.0.18-1ubuntu0.24.04.1
    libzmq5=4.3.5-1build2 libzmq3-dev=4.3.5-1build2
    libgmp-dev=2:6.3.0+dfsg-2ubuntu6.1 libc++-dev=1:18.0-59~exp2
    zlib1g-dev=1:1.3.dfsg-3.1ubuntu2.1
  )
  if [[ "${INSTALL_WEBUI:-false}" == true ]]; then
    required+=(nginx=1.24.0-2ubuntu7.15 certbot=2.9.0-1 python3-certbot-nginx=2.9.0-1)
  fi
  for specification in "${required[@]}"; do
    package="${specification%%=*}"
    expected="${specification#*=}"
    require_exact_package "$package" "$expected"
  done
}

install_postgresql18() {
  # Exact manifest: postgresql-18=$POSTGRES_VERSION and postgresql-client-18=$POSTGRES_VERSION.
  require_exact_package postgresql-18 "$POSTGRES_VERSION"
  require_exact_package postgresql-client-18 "$POSTGRES_VERSION"
  systemctl enable --now postgresql
}

setup_users() {
  if ! id -u miningcore >/dev/null 2>&1; then
    set_transaction_state CREATED_MININGCORE_USER created-miningcore-user miningcore
    useradd --system --home /opt/miningcore --shell /usr/sbin/nologin miningcore
  fi
  if ! id -u multiflex >/dev/null 2>&1; then
    set_transaction_state CREATED_MULTIFLEX_USER created-multiflex-user multiflex
    useradd --system --home /var/lib/multiflexcoin --shell /usr/sbin/nologin multiflex
  fi
}

capture_existing_postgres_schema_state() {
  local db_name="$1"

  IFS='|' read -r \
    PRE_AUX_TABLE PRE_AUX_POOL_INDEX PRE_AUX_RECOVERY_INDEX PRE_AUX_ACTIVE_BLOCK_INDEX \
    PRE_AUX_PARENT_COLUMN PRE_AUX_PARENT_NOT_NULL \
    PRE_AUX_PARENT_NETWORK_COLUMN PRE_AUX_PARENT_NETWORK_NOT_NULL \
    PRE_AUX_PARENT_DAEMON_COLUMN PRE_AUX_PARENT_DAEMON_NOT_NULL \
    PRE_AUX_CHAIN_COLUMN PRE_AUX_CHAIN_NOT_NULL \
    PRE_AUX_CHAIN_ID_COLUMN PRE_AUX_CHAIN_ID_NOT_NULL \
    PRE_AUX_NETWORK_ID_COLUMN PRE_AUX_NETWORK_ID_NOT_NULL \
    PRE_AUX_DAEMON_ID_COLUMN PRE_AUX_DAEMON_ID_NOT_NULL \
    PRE_AUX_PAYLOAD_COLUMN PRE_AUX_PAYLOAD_NOT_NULL \
    PRE_AUX_PAYLOAD_HASH_COLUMN PRE_AUX_PAYLOAD_HASH_NOT_NULL \
    PRE_AUX_OPERATION_KEY_COLUMN PRE_AUX_OPERATION_KEY_NOT_NULL \
    PRE_AUX_OPERATION_KEY_UNIQUE PRE_AUX_BLOCK_HASH_UNIQUE \
    PRE_AUX_OPERATION_KEY_CHECK PRE_AUX_REWARD_KEY_CHECK PRE_AUX_CLAIM_CHECK PRE_AUX_CHAIN_ID_CHECK \
    PRE_AUX_REWARD_KEY_COLUMN PRE_AUX_REWARD_KEY_NOT_NULL \
    PRE_AUX_CLAIM_OWNER_COLUMN PRE_AUX_CLAIM_EXPIRES_COLUMN PRE_AUX_CLAIM_GENERATION_COLUMN \
    PRE_PAYOUT_CYCLES_TABLE \
    PRE_OUTBOX_TABLE PRE_OUTBOX_POOL_INDEX PRE_OUTBOX_STATUS_INDEX PRE_OUTBOX_OPEN_INDEX \
    PRE_AUDIT_TABLE PRE_AUDIT_INDEX < <(
      sudo -u postgres psql -X -d "$db_name" -v ON_ERROR_STOP=1 -At -F '|' <<'SQL'
SELECT
  (to_regclass('public.auxpow_candidates') IS NOT NULL)::int,
  (to_regclass('public.idx_auxpow_candidates_pool_created') IS NOT NULL)::int,
  (to_regclass('public.idx_auxpow_candidates_recovery') IS NOT NULL)::int,
  (to_regclass('public.uq_auxpow_candidates_pool_active_block') IS NOT NULL)::int,
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'parentblockhash' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'parentblockhash' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'parentnetworkid' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'parentnetworkid' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'parentdaemonid' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'parentdaemonid' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarychain' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarychain' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarychainid' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarychainid' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarynetworkid' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarynetworkid' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarydaemonid' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxiliarydaemonid' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxpowpayload' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxpowpayload' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxpowpayloadhash' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'auxpowpayloadhash' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'operationkey' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'operationkey' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_constraint c WHERE c.conrelid = to_regclass('public.auxpow_candidates') AND c.contype = 'u' AND c.conkey = ARRAY[(SELECT a.attnum FROM pg_attribute a WHERE a.attrelid = c.conrelid AND a.attname = 'operationkey')]::smallint[] LIMIT 1), 0),
  COALESCE((SELECT 1 FROM pg_constraint c WHERE c.conrelid = to_regclass('public.auxpow_candidates') AND c.contype = 'u' AND c.conkey = ARRAY[(SELECT a.attnum FROM pg_attribute a WHERE a.attrelid = c.conrelid AND a.attname = 'blockhash')]::smallint[] LIMIT 1), 0),
  COALESCE((SELECT 1 FROM pg_constraint WHERE conrelid = to_regclass('public.auxpow_candidates') AND conname = 'auxpow_candidates_operationkey_consistent'), 0),
  COALESCE((SELECT 1 FROM pg_constraint WHERE conrelid = to_regclass('public.auxpow_candidates') AND conname = 'auxpow_candidates_rewardsnapshotkey_consistent'), 0),
  COALESCE((SELECT 1 FROM pg_constraint WHERE conrelid = to_regclass('public.auxpow_candidates') AND conname = 'auxpow_candidates_claim_consistent'), 0),
  COALESCE((SELECT 1 FROM pg_constraint WHERE conrelid = to_regclass('public.auxpow_candidates') AND conname = 'auxpow_candidates_auxiliarychainid_check'), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'rewardsnapshotkey' AND NOT attisdropped), 0),
  COALESCE((SELECT attnotnull::int FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'rewardsnapshotkey' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'claimowner' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'claimexpires' AND NOT attisdropped), 0),
  COALESCE((SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public.auxpow_candidates') AND attname = 'claimgeneration' AND NOT attisdropped), 0),
  (to_regclass('public.payout_worker_cycles') IS NOT NULL)::int,
  (to_regclass('public.payout_outbox') IS NOT NULL)::int,
  (to_regclass('public.idx_payout_outbox_pool_created') IS NOT NULL)::int,
  (to_regclass('public.idx_payout_outbox_status_updated') IS NOT NULL)::int,
  (to_regclass('public.uq_payout_outbox_pool_open') IS NOT NULL)::int,
  (to_regclass('public.payout_outbox_reconciliation_audit') IS NOT NULL)::int,
  (to_regclass('public.idx_payout_outbox_reconciliation_audit_batchkey') IS NOT NULL)::int;
SQL
    )

  local schema_variable schema_key schema_value
  for schema_variable in \
      PRE_AUX_TABLE PRE_AUX_POOL_INDEX PRE_AUX_RECOVERY_INDEX PRE_AUX_ACTIVE_BLOCK_INDEX \
      PRE_AUX_PARENT_COLUMN PRE_AUX_PARENT_NOT_NULL \
      PRE_AUX_PARENT_NETWORK_COLUMN PRE_AUX_PARENT_NETWORK_NOT_NULL \
      PRE_AUX_PARENT_DAEMON_COLUMN PRE_AUX_PARENT_DAEMON_NOT_NULL \
      PRE_AUX_CHAIN_COLUMN PRE_AUX_CHAIN_NOT_NULL \
      PRE_AUX_CHAIN_ID_COLUMN PRE_AUX_CHAIN_ID_NOT_NULL \
      PRE_AUX_NETWORK_ID_COLUMN PRE_AUX_NETWORK_ID_NOT_NULL \
      PRE_AUX_DAEMON_ID_COLUMN PRE_AUX_DAEMON_ID_NOT_NULL \
      PRE_AUX_PAYLOAD_COLUMN PRE_AUX_PAYLOAD_NOT_NULL \
      PRE_AUX_PAYLOAD_HASH_COLUMN PRE_AUX_PAYLOAD_HASH_NOT_NULL \
      PRE_AUX_OPERATION_KEY_COLUMN PRE_AUX_OPERATION_KEY_NOT_NULL \
      PRE_AUX_OPERATION_KEY_UNIQUE PRE_AUX_BLOCK_HASH_UNIQUE \
      PRE_AUX_OPERATION_KEY_CHECK PRE_AUX_REWARD_KEY_CHECK PRE_AUX_CLAIM_CHECK PRE_AUX_CHAIN_ID_CHECK \
      PRE_AUX_REWARD_KEY_COLUMN PRE_AUX_REWARD_KEY_NOT_NULL \
      PRE_AUX_CLAIM_OWNER_COLUMN PRE_AUX_CLAIM_EXPIRES_COLUMN PRE_AUX_CLAIM_GENERATION_COLUMN \
      PRE_PAYOUT_CYCLES_TABLE \
      PRE_OUTBOX_TABLE PRE_OUTBOX_POOL_INDEX PRE_OUTBOX_STATUS_INDEX PRE_OUTBOX_OPEN_INDEX \
      PRE_AUDIT_TABLE PRE_AUDIT_INDEX; do
    schema_value="${!schema_variable}"
    if [[ "$schema_value" != 0 && "$schema_value" != 1 ]]; then
      echo "Invalid captured PostgreSQL rollback state for $schema_variable" >&2
      return 1
    fi
    schema_key="${schema_variable,,}"
    schema_key="${schema_key//_/-}"
    set_transaction_state "$schema_variable" "$schema_key" "$schema_value"
  done
  set_transaction_state SCHEMA_ROLLBACK_DB schema-rollback-db "$db_name"
  set_transaction_state POSTGRES_SCHEMA_STATE_CAPTURED postgres-schema-state-captured true
}

postgres_schema_rollback_sql() {
  sudo -u postgres psql -X -d "$SCHEMA_ROLLBACK_DB" -v ON_ERROR_STOP=1 -c "$1" >/dev/null
}

preflight_payout_outbox_identity_migration() {
  local db_name="$1"
  sudo -u postgres psql -X -d "$db_name" -v ON_ERROR_STOP=1 <<'SQL'
DO $$
DECLARE
  has_rows boolean;
  required_columns boolean;
  invalid_rows boolean;
BEGIN
  IF to_regclass('public.payout_outbox') IS NULL THEN
    RETURN;
  END IF;
  EXECUTE 'SELECT EXISTS (SELECT 1 FROM public.payout_outbox)' INTO has_rows;
  IF NOT has_rows THEN
    RETURN;
  END IF;
  SELECT count(*) = 8 INTO required_columns
  FROM pg_attribute
  WHERE attrelid = 'public.payout_outbox'::regclass
    AND attname IN ('networkid', 'daemonid', 'walletid', 'reservations', 'paymentgeneration',
        'claimowner', 'claimfencing', 'claimexpires')
    AND NOT attisdropped;
  IF NOT required_columns THEN
    RAISE EXCEPTION 'payout_outbox contains legacy rows without reservations, payment generation, identity, and fenced claim fields';
  END IF;
  EXECUTE $query$
    SELECT EXISTS (
      SELECT 1 FROM public.payout_outbox
      WHERE networkid IS NULL OR networkid !~ '^[0-9a-f]{64}$'
         OR daemonid IS NULL OR daemonid !~ '^[0-9a-f]{64}$'
         OR walletid IS NULL OR walletid !~ '^[0-9a-f]{64}$'
         OR paymentgeneration IS NULL OR paymentgeneration !~ '^[0-9a-f]{64}$'
         OR reservations IS NULL OR jsonb_typeof(reservations) <> 'array'
         OR jsonb_array_length(reservations) = 0
         OR transactionid IS NOT NULL AND transactionid !~ '^[0-9a-f]{64}$'
         OR claimowner IS NOT NULL AND claimowner !~ '^[0-9a-f]{64}$'
         OR claimfencing IS NULL OR claimfencing < 0
         OR (claimowner IS NULL) <> (claimexpires IS NULL)
         OR status = 'broadcasting' AND
            (claimowner IS NULL OR claimexpires IS NULL OR claimfencing <= 0)
    )
  $query$ INTO invalid_rows;
  IF invalid_rows THEN
    RAISE EXCEPTION 'payout_outbox contains malformed or incomplete durable payout safety state';
  END IF;
END $$;
SQL
}

preflight_postgres_migration_namespace() {
  local db_name="$1"
  sudo -u postgres psql -X -d "$db_name" -v ON_ERROR_STOP=1 <<'SQL'
DO $$
DECLARE
  expected RECORD;
  actual_table OID;
BEGIN
  FOR expected IN SELECT * FROM (VALUES
    ('idx_auxpow_candidates_pool_created','auxpow_candidates'),
    ('idx_auxpow_candidates_recovery','auxpow_candidates'),
    ('uq_auxpow_candidates_pool_active_block','auxpow_candidates'),
    ('idx_payout_outbox_pool_created','payout_outbox'),
    ('idx_payout_outbox_status_updated','payout_outbox'),
    ('uq_payout_outbox_pool_open','payout_outbox'),
    ('idx_payout_outbox_reconciliation_audit_batchkey','payout_outbox_reconciliation_audit')
  ) AS names(index_name, table_name)
  LOOP
    SELECT i.indrelid INTO actual_table
    FROM pg_class c JOIN pg_index i ON i.indexrelid = c.oid
    WHERE c.relnamespace = 'public'::regnamespace AND c.relname = expected.index_name;
    IF FOUND AND actual_table <> to_regclass('public.' || expected.table_name) THEN
      RAISE EXCEPTION 'migration index % belongs to the wrong table', expected.index_name;
    END IF;
  END LOOP;
  IF to_regclass('public.payout_outbox_reconciliation_audit') IS NULL AND
      to_regclass('public.payout_outbox_reconciliation_audit_id_seq') IS NOT NULL THEN
    RAISE EXCEPTION 'reconciliation audit sequence namespace conflict';
  END IF;
END $$;
SQL
}

# Exercise the complete ordered migration chain against an isolated copy of only
# the durable tables it can inspect or mutate. This catches casts, NOT NULL,
# constraint validation, uniqueness, and idempotence failures before publishing
# the forward-only schema fence or touching the live schema.
preflight_ordered_postgres_migrations() {
  local db_name="$1"
  local db_user="$2"
  local probe_db="mflex_preflight_${$}_${RANDOM}"
  local table
  local -a table_args=()

  [[ "$probe_db" =~ ^[A-Za-z_][A-Za-z0-9_]{0,62}$ ]] || return 1
  [[ "$db_user" =~ ^[A-Za-z_][A-Za-z0-9_-]{0,62}$ ]] || return 1
  preflight_postgres_migration_namespace "$db_name" || return 1
  preflight_payout_outbox_identity_migration "$db_name" || return 1

  (
    set -euo pipefail
    local probe_created=false
    cleanup_migration_probe() {
      if [[ "$probe_created" == true ]]; then
        sudo -u postgres dropdb --if-exists "$probe_db" >/dev/null 2>&1 || true
      fi
    }
    trap cleanup_migration_probe EXIT

    if [[ "$(sudo -u postgres psql -X -tAc \
        "SELECT count(*) FROM pg_database WHERE datname = '$probe_db'")" != 0 ]]; then
      echo "Migration preflight database name collision: $probe_db" >&2
      return 1
    fi
    sudo -u postgres createdb --owner="$db_user" "$probe_db" || return 1
    probe_created=true
    for table in auxpow_candidates payout_worker_cycles payout_outbox payout_outbox_reconciliation_audit; do
      if [[ "$(sudo -u postgres psql -X -d "$db_name" -tAc \
          "SELECT to_regclass('public.$table') IS NOT NULL")" == t ]]; then
        table_args+=("--table=public.$table")
      fi
    done

    if ((${#table_args[@]} > 0)); then
      sudo -u postgres pg_dump --schema-only --no-owner --no-acl "${table_args[@]}" "$db_name" |
        sudo -u postgres env PGOPTIONS="-c role=$db_user" \
          psql -X -d "$probe_db" -v ON_ERROR_STOP=1 >/dev/null || return 1
      sudo -u postgres pg_dump --data-only --no-owner --no-acl "${table_args[@]}" "$db_name" |
        sudo -u postgres env PGOPTIONS="-c role=$db_user" \
          psql -X -d "$probe_db" -v ON_ERROR_STOP=1 >/dev/null || return 1
    fi

    sudo -u postgres psql -X -d "$probe_db" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_auxpow_candidates.sql" >/dev/null || return 1
    sudo -u postgres psql -X -d "$probe_db" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_identity.sql" >/dev/null || return 1
    sudo -u postgres psql -X -d "$probe_db" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_reconciliation_audit.sql" >/dev/null || return 1

    # Idempotence is part of compatibility, not an optional post-deploy check.
    sudo -u postgres psql -X -d "$probe_db" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_auxpow_candidates.sql" >/dev/null || return 1
    sudo -u postgres psql -X -d "$probe_db" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_identity.sql" >/dev/null || return 1
    sudo -u postgres psql -X -d "$probe_db" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_reconciliation_audit.sql" >/dev/null || return 1
  )
}

rollback_existing_postgres_schema() {
  [[ "${POSTGRES_SCHEMA_STATE_CAPTURED:-false}" == true ]] || return 0
  local failed=false

  if [[ "${AUDIT_MIGRATION_APPLIED:-false}" == true ]]; then
    if [[ "$PRE_AUDIT_TABLE" == 0 ]]; then
      postgres_schema_rollback_sql 'DROP TABLE IF EXISTS public.payout_outbox_reconciliation_audit;' || failed=true
    elif [[ "$PRE_AUDIT_INDEX" == 0 ]]; then
      postgres_schema_rollback_sql 'DROP INDEX IF EXISTS public.idx_payout_outbox_reconciliation_audit_batchkey;' || failed=true
    fi
  fi

  if [[ "${AUXPOW_MIGRATION_APPLIED:-false}" == true ]]; then
    if [[ "$PRE_PAYOUT_CYCLES_TABLE" == 0 ]]; then
      postgres_schema_rollback_sql 'DROP TABLE IF EXISTS public.payout_worker_cycles;' || failed=true
    fi
    if [[ "$PRE_OUTBOX_TABLE" == 0 ]]; then
      postgres_schema_rollback_sql 'DROP TABLE IF EXISTS public.payout_outbox;' || failed=true
    else
      [[ "$PRE_OUTBOX_OPEN_INDEX" == 1 ]] || postgres_schema_rollback_sql 'DROP INDEX IF EXISTS public.uq_payout_outbox_pool_open;' || failed=true
      [[ "$PRE_OUTBOX_STATUS_INDEX" == 1 ]] || postgres_schema_rollback_sql 'DROP INDEX IF EXISTS public.idx_payout_outbox_status_updated;' || failed=true
      [[ "$PRE_OUTBOX_POOL_INDEX" == 1 ]] || postgres_schema_rollback_sql 'DROP INDEX IF EXISTS public.idx_payout_outbox_pool_created;' || failed=true
    fi

    if [[ "$PRE_AUX_TABLE" == 0 ]]; then
      postgres_schema_rollback_sql 'DROP TABLE IF EXISTS public.auxpow_candidates;' || failed=true
    else
      [[ "$PRE_AUX_ACTIVE_BLOCK_INDEX" == 1 ]] || postgres_schema_rollback_sql 'DROP INDEX IF EXISTS public.uq_auxpow_candidates_pool_active_block;' || failed=true
      [[ "$PRE_AUX_RECOVERY_INDEX" == 1 ]] || postgres_schema_rollback_sql 'DROP INDEX IF EXISTS public.idx_auxpow_candidates_recovery;' || failed=true
      [[ "$PRE_AUX_POOL_INDEX" == 1 ]] || postgres_schema_rollback_sql 'DROP INDEX IF EXISTS public.idx_auxpow_candidates_pool_created;' || failed=true
      postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_operationkey_consistent;' || failed=true
      if [[ "$PRE_AUX_OPERATION_KEY_CHECK" == 1 ]]; then
        postgres_schema_rollback_sql "ALTER TABLE public.auxpow_candidates ADD CONSTRAINT auxpow_candidates_operationkey_consistent CHECK(operationkey = octet_length(poolid)::text || ':' || poolid || octet_length(blockhash)::text || ':' || blockhash || octet_length(parentblockhash)::text || ':' || parentblockhash || octet_length(auxpowpayloadhash)::text || ':' || auxpowpayloadhash);" || failed=true
      fi
      if [[ "$PRE_AUX_REWARD_KEY_CHECK" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_rewardsnapshotkey_consistent;' || failed=true
      fi
      postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_auxiliarychainid_check;' || failed=true
      if [[ "$PRE_AUX_CHAIN_ID_CHECK" == 1 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ADD CONSTRAINT auxpow_candidates_auxiliarychainid_check CHECK(auxiliarychainid > 0);' || failed=true
      fi
      if [[ "$PRE_AUX_CLAIM_CHECK" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_claim_consistent;' || failed=true
      fi
      if [[ "$PRE_AUX_OPERATION_KEY_UNIQUE" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_operationkey_key;' || failed=true
      fi
      if [[ "$PRE_AUX_BLOCK_HASH_UNIQUE" == 1 ]]; then
        postgres_schema_rollback_sql 'DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conrelid = '\''public.auxpow_candidates'\''::regclass AND c.contype = '\''u'\'' AND c.conkey = ARRAY[(SELECT a.attnum FROM pg_attribute a WHERE a.attrelid = c.conrelid AND a.attname = '\''blockhash'\'')]::smallint[]) THEN ALTER TABLE public.auxpow_candidates ADD CONSTRAINT auxpow_candidates_blockhash_key UNIQUE (blockhash); END IF; END $$;' || failed=true
      fi
      if [[ "$PRE_AUX_OPERATION_KEY_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS operationkey;' || failed=true
      elif [[ "$PRE_AUX_OPERATION_KEY_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN operationkey DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_PARENT_NETWORK_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS parentnetworkid;' || failed=true
      elif [[ "$PRE_AUX_PARENT_NETWORK_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN parentnetworkid DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_PARENT_DAEMON_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS parentdaemonid;' || failed=true
      elif [[ "$PRE_AUX_PARENT_DAEMON_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN parentdaemonid DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_CLAIM_EXPIRES_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS claimexpires;' || failed=true
      fi
      if [[ "$PRE_AUX_CLAIM_OWNER_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS claimowner;' || failed=true
      fi
      if [[ "$PRE_AUX_CLAIM_GENERATION_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS claimgeneration;' || failed=true
      fi
      if [[ "$PRE_AUX_REWARD_KEY_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS rewardsnapshotkey;' || failed=true
      elif [[ "$PRE_AUX_REWARD_KEY_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN rewardsnapshotkey DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_CHAIN_ID_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS auxiliarychainid;' || failed=true
      elif [[ "$PRE_AUX_CHAIN_ID_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN auxiliarychainid DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_NETWORK_ID_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS auxiliarynetworkid;' || failed=true
      elif [[ "$PRE_AUX_NETWORK_ID_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN auxiliarynetworkid DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_DAEMON_ID_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS auxiliarydaemonid;' || failed=true
      elif [[ "$PRE_AUX_DAEMON_ID_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN auxiliarydaemonid DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_CHAIN_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS auxiliarychain;' || failed=true
      elif [[ "$PRE_AUX_CHAIN_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN auxiliarychain DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_PAYLOAD_HASH_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS auxpowpayloadhash;' || failed=true
      elif [[ "$PRE_AUX_PAYLOAD_HASH_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN auxpowpayloadhash DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_PAYLOAD_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS auxpowpayload;' || failed=true
      elif [[ "$PRE_AUX_PAYLOAD_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN auxpowpayload DROP NOT NULL;' || failed=true
      fi
      if [[ "$PRE_AUX_PARENT_COLUMN" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates DROP COLUMN IF EXISTS parentblockhash;' || failed=true
      elif [[ "$PRE_AUX_PARENT_NOT_NULL" == 0 ]]; then
        postgres_schema_rollback_sql 'ALTER TABLE public.auxpow_candidates ALTER COLUMN parentblockhash DROP NOT NULL;' || failed=true
      fi
    fi
  fi

  [[ "$failed" == false ]]
}

setup_postgres_schema() {
  local db_name="${MININGCORE_DB_NAME:-miningcore}"
  local db_user="${MININGCORE_DB_USER:-miningcore}"
  local db_password role_exists database_exists database_owner schema_present

  if [[ ! "$db_user" =~ ^[A-Za-z_][A-Za-z0-9_-]{0,62}$ ]]; then
    echo "MININGCORE_DB_USER contains invalid characters" >&2
    return 1
  fi

  role_exists="$(
    sudo -u postgres psql -v ON_ERROR_STOP=1 -v db_user="$db_user" -At <<'SQL'
SELECT 1 FROM pg_roles WHERE rolname = :'db_user';
SQL
  )"
  role_exists="$(tr -d '[:space:]' <<<"$role_exists")"
  database_exists="$(
    sudo -u postgres psql -v ON_ERROR_STOP=1 -v db_name="$db_name" -At <<'SQL'
SELECT 1 FROM pg_database WHERE datname = :'db_name';
SQL
  )"
  database_exists="$(tr -d '[:space:]' <<<"$database_exists")"
  if [[ "$role_exists" != "$database_exists" ]]; then
    echo "PostgreSQL role/database identity is inconsistent; refusing partial ownership mutation" >&2
    return 1
  fi
  if [[ "$role_exists" == 1 ]]; then
    if [[ -z "${MININGCORE_DB_PASSWORD:-}" ]]; then
      echo "Existing PostgreSQL role requires MININGCORE_DB_PASSWORD; refusing an implicit credential rotation" >&2
      return 1
    fi
    db_password="$MININGCORE_DB_PASSWORD"
    database_owner="$(sudo -u postgres psql -X -v ON_ERROR_STOP=1 -v db_name="$db_name" -At <<'SQL'
SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = :'db_name';
SQL
    )"
    if [[ "$database_owner" != "$db_user" ]]; then
      echo "Existing PostgreSQL database must be owned by its configured role" >&2
      return 1
    fi
    schema_present="$(sudo -u postgres psql -X -d "$db_name" -tAc "SELECT to_regclass('public.shares') IS NOT NULL")"
    if [[ "$schema_present" != t ]]; then
      echo "Existing PostgreSQL database has no Miningcore schema; refusing partial in-place initialization" >&2
      return 1
    fi
    capture_existing_postgres_schema_state "$db_name"
    preflight_ordered_postgres_migrations "$db_name" "$db_user"
  else
    db_password="${MININGCORE_DB_PASSWORD:-$(random_secret)}"
  fi
  MININGCORE_DB_NAME="$db_name"
  MININGCORE_DB_USER="$db_user"
  MININGCORE_DB_PASSWORD="$db_password"

  if [[ "$role_exists" != 1 ]]; then
    set_transaction_state CREATED_POSTGRES_ROLE created-postgres-role "$db_user"
    MININGCORE_DB_PASSWORD="$db_password" sudo --preserve-env=MININGCORE_DB_PASSWORD -u postgres \
      psql -v ON_ERROR_STOP=1 -v db_user="$db_user" <<'SQL'
\getenv db_password MININGCORE_DB_PASSWORD
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L', :'db_user', :'db_password')\gexec
SQL
    set_transaction_state CREATED_POSTGRES_DATABASE created-postgres-database "$db_name"
    sudo -u postgres psql -v ON_ERROR_STOP=1 -v db_name="$db_name" -v db_user="$db_user" <<'SQL'
SELECT format('CREATE DATABASE %I OWNER %I', :'db_name', :'db_user')\gexec
SQL
  fi

  if [[ "$role_exists" != 1 ]]; then
    sudo -u postgres psql -v ON_ERROR_STOP=1 -v db_name="$db_name" -v db_user="$db_user" <<'SQL'
SELECT format('GRANT ALL PRIVILEGES ON DATABASE %I TO %I', :'db_name', :'db_user')\gexec
SQL
  fi

  if [[ "$role_exists" == 1 ]]; then
    PGPASSWORD="$db_password" psql -h 127.0.0.1 -U "$db_user" -d "$db_name" \
      -v ON_ERROR_STOP=1 -tAc 'SELECT 1' | grep -qx 1
  fi

  # Pass the configured database role as a quoted psql identifier. The SQL scripts
  # retain miningcore as their default for direct/manual execution.
  if ! sudo -u postgres psql -d "$db_name" -tAc "SELECT to_regclass('public.shares')" | grep -q shares; then
    sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/createdb.sql"
  fi
  # Existing production databases are migrated only after every reversible
  # installation step has completed. A fresh database belongs entirely to this
  # transaction and can safely be removed before commit.
  if [[ "$role_exists" == 1 ]]; then
    set_transaction_state POSTGRES_MIGRATION_PENDING postgres-migration-pending true
  else
    sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_auxpow_candidates.sql"
    sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_identity.sql"
    sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
      < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_reconciliation_audit.sql"
    sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v db_user="$db_user" <<'SQL'
SELECT format('GRANT USAGE ON SCHEMA public TO %I', :'db_user')\gexec
SELECT format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO %I', :'db_user')\gexec
SELECT format('GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA public TO %I', :'db_user')\gexec
SELECT format('ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %I', :'db_user')\gexec
SELECT format('ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO %I', :'db_user')\gexec
SQL
  fi
}

apply_pending_postgres_migrations() {
  local db_name="${MININGCORE_DB_NAME:-miningcore}"
  local db_user="${MININGCORE_DB_USER:-miningcore}"

  [[ "${POSTGRES_MIGRATION_PENDING:-false}" == true ]] || return 0

  # Recheck against a fresh isolated snapshot immediately before the
  # forward-only journal fence, closing the setup-to-commit race window.
  preflight_ordered_postgres_migrations "$db_name" "$db_user"

  # Publish the irreversible fence before invoking transaction-wrapped SQL. A
  # crash immediately after COMMIT can therefore only resume forward.
  set_transaction_state POSTGRES_SCHEMA_COMMITTED postgres-schema-committed true
  record_transaction_state phase schema-forward-pending
  set_transaction_state AUXPOW_MIGRATION_APPLIED auxpow-migration-applied true
  sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
    < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_auxpow_candidates.sql"
  sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
    < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_identity.sql"
  set_transaction_state AUDIT_MIGRATION_APPLIED audit-migration-applied true
  sudo -u postgres psql -d "$db_name" -v ON_ERROR_STOP=1 -v miningcore_role="$db_user" \
    < "$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_reconciliation_audit.sql"
  set_transaction_state POSTGRES_MIGRATION_PENDING postgres-migration-pending false
}

create_ephemeral_build_user() {
  local build_root="$1"
  local build_user="poolbuild-$RANDOM-$$"

  if id "$build_user" >/dev/null 2>&1; then
    echo "Refusing to reuse existing build identity $build_user" >&2
    return 1
  fi
  set_transaction_state ACTIVE_BUILD_USER active-build-user "$build_user"
  set_transaction_state CREATED_BUILD_USER created-build-user "$build_user"
  useradd --system --no-create-home --home-dir "$build_root" --shell /usr/sbin/nologin "$build_user"
  chown "$build_user:$build_user" "$build_root"
  chmod 0700 "$build_root"
}

retire_ephemeral_build_user() {
  local build_user="$1" uid
  uid="$(id -u "$build_user")"

  pkill -KILL -u "$uid" 2>/dev/null || true
  userdel "$build_user"
  if [[ "${ACTIVE_BUILD_USER:-}" == "$build_user" ]]; then
    set_transaction_state ACTIVE_BUILD_USER active-build-user ""
  fi
  set_transaction_state CREATED_BUILD_USER created-build-user ""
}

cleanup_active_build_identity() {
  if [[ -n "${ACTIVE_BUILD_USER:-}" ]] && id "$ACTIVE_BUILD_USER" >/dev/null 2>&1; then
    retire_ephemeral_build_user "$ACTIVE_BUILD_USER"
  fi
  if [[ -n "${ACTIVE_BUILD_ROOT:-}" ]]; then
    case "$ACTIVE_BUILD_ROOT" in
      /var/tmp/miningcore-build.*|/var/tmp/multiflex-build.*) ;;
      *) echo "Refusing unsafe build-root cleanup: $ACTIVE_BUILD_ROOT" >&2; return 1 ;;
    esac
    rm -rf -- "$ACTIVE_BUILD_ROOT"
    if [[ -d "${INSTALL_TRANSACTION_DIR:-}" ]]; then
      set_transaction_state ACTIVE_BUILD_ROOT active-build-root ""
    else
      ACTIVE_BUILD_ROOT=""
    fi
  fi
}

installer_exit_handler() {
  local status=$?

  cleanup_active_build_identity
  if [[ "${INSTALL_TRANSACTION_ACTIVE:-false}" == true ]]; then
    rollback_install_transaction "$status"
  elif [[ "${INSTALL_TRANSACTION_ACTIVE:-false}" == initializing ]]; then
    rm -rf -- "${INSTALL_TRANSACTION_DIR:-}" || status=1
  fi
  exit "$status"
}

validate_unprivileged_build_tree() {
  python3 - "$1" <<'PY'
import os
import stat
import sys

root = os.path.abspath(sys.argv[1])
for parent, directories, files in os.walk(root, topdown=True, followlinks=False):
    for name in directories + files:
        path = os.path.join(parent, name)
        metadata = os.lstat(path)
        mode = metadata.st_mode
        if not (stat.S_ISDIR(mode) or stat.S_ISREG(mode)):
            raise SystemExit(f"unsafe build artifact type: {path}")
        if stat.S_ISREG(mode) and metadata.st_nlink != 1:
            raise SystemExit(f"hard-linked build artifact rejected: {path}")
        if mode & (stat.S_ISUID | stat.S_ISGID):
            raise SystemExit(f"set-id build artifact rejected: {path}")
PY
}

ensure_secure_root_directory() {
  local path="$1"
  local mode="$2"
  local uid permissions

  if [[ -e "$path" ]] || [[ -L "$path" ]]; then
    if [[ -L "$path" ]] || [[ ! -d "$path" ]]; then
      echo "$path must be a real directory" >&2
      return 1
    fi
    read -r uid permissions < <(stat -c '%u %a' -- "$path")
    if [[ "$uid" != 0 ]] || (( (8#$permissions & 8#022) != 0 )); then
      echo "$path must be root-owned and not group/world-writable" >&2
      return 1
    fi
  else
    install -d -o root -g root -m "$mode" "$path"
  fi
}

ensure_service_directory() {
  local path="$1"
  local owner="$2"
  local group="$3"
  local mode="$4"

  if [[ -L "$path" ]] || { [[ -e "$path" ]] && [[ ! -d "$path" ]]; }; then
    echo "$path must be a real directory" >&2
    return 1
  fi
  install -d -o "$owner" -g "$group" -m "$mode" "$path"
}

canonical_miningcore_source_sha256() {
  python3 -B "$REPO_ROOT/contrib/install/canonical-source-v2.py" "$REPO_ROOT" --digest-only
}

portable_miningcore_source_sha256() {
  python3 -B "$REPO_ROOT/contrib/install/canonical-source-v2.py" "$1" \
    --portable-inventory "$2"
}

normalize_miningcore_release_permissions() {
  local release_dir="$1"

  find "$release_dir" -xdev -mindepth 1 -maxdepth 1 -type f \
    -exec chmod 0644 -- {} +
  chmod 0755 "$release_dir/Miningcore"
  chmod 0755 "$release_dir"
}

build_install_miningcore() {
  local release_dir build_root build_src build_output build_user source_inventory
  local source_sha256 portable_source_sha256 copied_portable_source_sha256
  local source_head source_sha256_after_copy dotnet_sdk

  ensure_secure_root_directory /opt 0755
  ensure_secure_root_directory /opt/miningcore-releases 0755
  ensure_service_directory /etc/miningcore root miningcore 0750
  ensure_service_directory /var/log/miningcore miningcore miningcore 0750
  build_root="/var/tmp/miningcore-build.$(random_secret)"
  set_transaction_state ACTIVE_BUILD_ROOT active-build-root "$build_root"
  install -d -o root -g root -m 0700 "$build_root"
  create_ephemeral_build_user "$build_root"
  build_user="$CREATED_BUILD_USER"
  build_src="$build_root/source"
  build_output="$build_root/output"
  source_inventory="$build_root/source-files"
  install -d -o "$build_user" -g "$build_user" -m 0700 "$build_src" "$build_output"

  source_sha256="$(canonical_miningcore_source_sha256)"
  if [[ "$source_sha256" != "$MININGCORE_SOURCE_SHA256" ]]; then
    echo "Miningcore source does not match reviewed canonical digest: expected $MININGCORE_SOURCE_SHA256, found $source_sha256" >&2
    exit 1
  fi
  source_head="$(git -C "$REPO_ROOT" rev-parse HEAD)"
  if [[ ! "$source_head" =~ ^[0-9a-f]{40}$ ]]; then
    echo "Miningcore source HEAD is not a full lowercase commit hash" >&2
    exit 1
  fi
  python3 -B "$REPO_ROOT/contrib/install/canonical-source-v2.py" "$REPO_ROOT" \
    --write-build-inventory "$source_inventory"
  portable_source_sha256="$(portable_miningcore_source_sha256 "$REPO_ROOT" "$source_inventory")"

  tar -C "$REPO_ROOT" --null --no-recursion --files-from="$source_inventory" -cf - \
    | tar -C "$build_src" -xf -

  copied_portable_source_sha256="$(portable_miningcore_source_sha256 "$build_src" "$source_inventory")"
  if [[ "$copied_portable_source_sha256" != "$portable_source_sha256" ]]; then
    echo "Copied Miningcore build source does not match the reviewed source inventory" >&2
    exit 1
  fi
  source_sha256_after_copy="$(canonical_miningcore_source_sha256)"
  if [[ "$source_sha256_after_copy" != "$source_sha256" ]]; then
    echo "Miningcore source changed while preparing the isolated build copy" >&2
    exit 1
  fi
  chown -R "$build_user:$build_user" "$build_root"

  echo "Publishing Miningcore (.NET 10). This also builds native hashing libraries..."
  (cd "$build_src" && runuser -u "$build_user" -- env HOME="$build_root" \
    DOTNET_CLI_HOME="$build_root" DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    NUGET_PACKAGES="$build_root/.nuget/packages" \
    dotnet restore src/Miningcore/Miningcore.csproj --locked-mode)
  (cd "$build_src" && runuser -u "$build_user" -- env HOME="$build_root" \
    DOTNET_CLI_HOME="$build_root" DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    NUGET_PACKAGES="$build_root/.nuget/packages" \
    BUILD_JOBS="${BUILD_JOBS:-$(nproc)}" dotnet publish src/Miningcore/Miningcore.csproj \
    --no-restore -c Release --framework net10.0 -o "$build_output" \
    -p:DisableGitVersionTask=true -p:Version=1.0.0 -p:AssemblyVersion=1.0.0.0 \
    -p:FileVersion=1.0.0.0 -p:InformationalVersion="1.0.0.0-reviewed.$source_head" \
    -p:RepositoryCommit="$source_head" -p:RepositoryBranch=reviewed-source)
  retire_ephemeral_build_user "$build_user"
  chown -R root:root "$build_root"
  chmod 0700 "$build_root"
  validate_unprivileged_build_tree "$build_output"

  if [[ ! -f "$build_output/Miningcore" ]] || [[ -L "$build_output/Miningcore" ]]; then
    echo "Miningcore publish did not produce a regular Miningcore executable" >&2
    rm -rf -- "$build_root"
    exit 1
  fi
  release_dir="/opt/miningcore-releases/.staging.$(random_secret)"
  set_transaction_state PENDING_MININGCORE_RELEASE pending-miningcore-release "$release_dir"
  install -d -o root -g root -m 0700 "$release_dir"
  cp -a --no-preserve=ownership -- "$build_output/." "$release_dir/"
  dotnet_sdk="$(dotnet --version)"
  cat > "$release_dir/MININGCORE-PROVENANCE" <<EOF
format=MFLEX-MININGCORE-PROVENANCE-V1
source_head=$source_head
source_sha256=$source_sha256
portable_source_sha256=$copied_portable_source_sha256
dotnet_sdk=$dotnet_sdk
framework=net10.0
configuration=Release
restore=dotnet restore src/Miningcore/Miningcore.csproj --locked-mode
publish=dotnet publish src/Miningcore/Miningcore.csproj --no-restore -c Release --framework net10.0 -p:DisableGitVersionTask=true -p:Version=1.0.0 -p:AssemblyVersion=1.0.0.0 -p:FileVersion=1.0.0.0 -p:InformationalVersion=1.0.0.0-reviewed.$source_head -p:RepositoryCommit=$source_head -p:RepositoryBranch=reviewed-source
EOF
  (
    cd "$release_dir"
    LC_ALL=C find . -xdev -type f ! -name PAYLOAD-SHA256SUMS -print0 \
      | LC_ALL=C sort -z \
      | xargs -0 -r sha256sum > PAYLOAD-SHA256SUMS
    sha256sum --check PAYLOAD-SHA256SUMS >/dev/null
  )
  normalize_miningcore_release_permissions "$release_dir"
  rm -rf -- "$build_root"
  set_transaction_state ACTIVE_BUILD_ROOT active-build-root ""
  chown -R root:root "$release_dir"
  chmod -R go-w "$release_dir"
}

build_install_multiflexcoin() {
  local src_dir
  local repo_url="${MFLEX_REPO_URL:-https://github.com/Aalnase/multiflexcoin.git}"
  local commit="${MFLEX_COMMIT:-fc5a9e90114dbd900172f5888fb68c2d1202fb91}"
  local build_root build_user stage release_dir toolchain

  validate_multiflex_source_settings "$repo_url" "$commit"
  ensure_secure_root_directory /opt 0755
  ensure_secure_root_directory /opt/multiflexcoin-releases 0755
  ensure_secure_root_directory /usr 0755
  ensure_secure_root_directory /usr/local 0755
  ensure_secure_root_directory /usr/local/bin 0755
  ensure_service_directory /etc/multiflexcoin root multiflex 0750
  ensure_service_directory /var/lib/multiflexcoin multiflex multiflex 0750
  build_root="/var/tmp/multiflex-build.$(random_secret)"
  set_transaction_state ACTIVE_BUILD_ROOT active-build-root "$build_root"
  install -d -o root -g root -m 0700 "$build_root"
  create_ephemeral_build_user "$build_root"
  build_user="$CREATED_BUILD_USER"
  src_dir="$build_root/source"
  stage="$build_root/stage"
  install -d -o "$build_user" -g "$build_user" -m 0700 "$src_dir" "$stage"

  runuser -u "$build_user" -- git -C "$src_dir" init
  runuser -u "$build_user" -- git -C "$src_dir" remote add origin "$repo_url"
  runuser -u "$build_user" -- git -C "$src_dir" fetch --no-tags --depth 1 origin "$commit"
  runuser -u "$build_user" -- git -C "$src_dir" checkout --detach FETCH_HEAD
  if [[ "$(runuser -u "$build_user" -- git -C "$src_dir" rev-parse HEAD)" != "$commit" ]]; then
    echo "Multiflex source checkout does not match MFLEX_COMMIT" >&2
    exit 1
  fi

  echo "Building Multiflex Core daemon/CLI from source. This can take a while..."
  # Only daemon + CLI are installed for pool servers. Skip Qt/GUI dependencies and
  # USDT tracing dependencies so fresh VPS installs do not spend time downloading
  # or building components that are not needed for headless pool operation.
  runuser -u "$build_user" -- make -C "$src_dir/depends" NO_QT=1 NO_USDT=1 -j"${BUILD_JOBS:-$(nproc)}"
  IFS= read -r -d '' toolchain < <(find "$src_dir/depends" -type f -name toolchain.cmake -print0)
  if [[ -z "$toolchain" ]]; then
    echo "Could not locate Multiflex depends toolchain.cmake" >&2
    exit 1
  fi
  runuser -u "$build_user" -- cmake -S "$src_dir" -B "$src_dir/build" --toolchain "$toolchain" \
    -DCMAKE_BUILD_TYPE=Release -DBUILD_GUI=OFF -DBUILD_TESTS=OFF -DBUILD_BENCH=OFF
  runuser -u "$build_user" -- cmake --build "$src_dir/build" --parallel "${BUILD_JOBS:-$(nproc)}" --target bitcoind bitcoin-cli
  # Install only the daemon and CLI components. Installing all components would
  # also try to install the optional wrapper binary, which is disabled in this
  # build and may not exist.
  runuser -u "$build_user" -- cmake --install "$src_dir/build" --prefix "$stage" --strip --component bitcoind
  runuser -u "$build_user" -- cmake --install "$src_dir/build" --prefix "$stage" --strip --component bitcoin-cli
  retire_ephemeral_build_user "$build_user"
  chown -R root:root "$build_root"
  chmod 0700 "$build_root"
  validate_unprivileged_build_tree "$stage"
  if [[ ! -x "$stage/bin/multiflexd" ]] || [[ ! -x "$stage/bin/multiflex-cli" ]]; then
    echo "Multiflex staged install did not produce the exact daemon/CLI allowlist" >&2
    exit 1
  fi
  if [[ "$(find "$stage" -type f -printf '%P\n' | sort)" != $'bin/multiflex-cli\nbin/multiflexd' ]]; then
    echo "Multiflex staged install contains unexpected files" >&2
    exit 1
  fi
  release_dir="/opt/multiflexcoin-releases/.staging.$(random_secret)"
  set_transaction_state PENDING_MULTIFLEX_RELEASE pending-multiflex-release "$release_dir"
  install -d -o root -g root -m 0700 "$release_dir"
  install -d -o root -g root -m 0755 "$release_dir/bin"
  install -o root -g root -m 0755 "$stage/bin/multiflexd" "$release_dir/bin/multiflexd"
  install -o root -g root -m 0755 "$stage/bin/multiflex-cli" "$release_dir/bin/multiflex-cli"
  rm -rf -- "$build_root"
  set_transaction_state ACTIVE_BUILD_ROOT active-build-root ""
}

initialize_transaction_paths() {
  TRANSACTION_PATHS=(
    /etc/miningcore/config.json
    /etc/multiflexcoin/multiflex.conf
    /etc/systemd/system/miningcore.service
    /etc/systemd/system/multiflexd.service
    /etc/systemd/system/miningcore.service.d/00-installer-transaction.conf
    /etc/systemd/system/multiflexd.service.d/00-installer-transaction.conf
    /etc/systemd/system/aalnase-pool-maintenance.timer.d/00-installer-transaction.conf
    /etc/sysctl.d/99-aalnase-pool-hardening.conf
    /etc/fail2ban/jail.d/sshd-aalnase.conf
    /etc/logrotate.d/miningcore
    /etc/logrotate.d/multiflexcoin
    /etc/systemd/journald.conf.d/99-aalnase-pool-retention.conf
    /usr/local/sbin/aalnase-pool-maintenance.sh
    /etc/systemd/system/aalnase-pool-maintenance.service
    /etc/systemd/system/aalnase-pool-maintenance.timer
  )
}

record_transaction_state() {
  local key="$1" value="${2-}" temporary
  [[ "$key" =~ ^[a-z0-9-]+$ ]] || {
    echo "Unsafe transaction-state key: $key" >&2
    return 1
  }
  temporary="$(mktemp -p "$INSTALL_TRANSACTION_DIR" ".state-$key.XXXXXXXX")"
  printf '%s\n' "$value" > "$temporary"
  chown root:root "$temporary"
  chmod 0600 "$temporary"
  sync -f -- "$temporary"
  mv -fT -- "$temporary" "$INSTALL_TRANSACTION_DIR/state-$key"
  sync -f -- "$INSTALL_TRANSACTION_DIR"
}

read_transaction_state() {
  local key="$1" fallback="${2-}" path
  path="$INSTALL_TRANSACTION_DIR/state-$key"
  if [[ -L "$path" ]]; then
    echo "Unsafe transaction-state link: $path" >&2
    return 1
  fi
  if [[ -f "$path" ]]; then
    IFS= read -r REPLY < "$path" || [[ -z "$REPLY" ]]
    printf '%s' "$REPLY"
  else
    printf '%s' "$fallback"
  fi
}

set_transaction_state() {
  local variable="$1" key="$2" value="${3-}"
  printf -v "$variable" '%s' "$value"
  record_transaction_state "$key" "$value"
}

legacy_optional_transaction_key() {
  case "$1" in
    transaction-mode|upgrade-*|postgres-schema-state-captured|postgres-migration-pending|\
postgres-schema-committed|auxpow-migration-applied|\
audit-migration-applied|schema-rollback-db|pre-*) return 0 ;;
    *) return 1 ;;
  esac
}

load_install_transaction_state() {
  local variable key fallback path format_path
  format_path="$INSTALL_TRANSACTION_DIR/state-journal-format-version"
  if [[ -L "$format_path" ]]; then
    echo "Unsafe transaction journal format link: $format_path" >&2
    return 1
  elif [[ -f "$format_path" ]]; then
    JOURNAL_FORMAT_VERSION="$(read_transaction_state journal-format-version)"
  else
    JOURNAL_FORMAT_VERSION=1
  fi
  [[ "$JOURNAL_FORMAT_VERSION" == 1 || "$JOURNAL_FORMAT_VERSION" == 2 ]] || {
    echo "Unsupported transaction journal format: $JOURNAL_FORMAT_VERSION" >&2
    return 1
  }

  while read -r variable key fallback; do
    path="$INSTALL_TRANSACTION_DIR/state-$key"
    if [[ -L "$path" || ! -f "$path" ]]; then
      if [[ ! -L "$path" && "$JOURNAL_FORMAT_VERSION" == 1 ]] &&
          legacy_optional_transaction_key "$key"; then
        printf -v "$variable" '%s' "$fallback"
        continue
      fi
      echo "Incomplete durable transaction journal: $path" >&2
      return 1
    fi
    printf -v "$variable" '%s' "$(read_transaction_state "$key" "$fallback")"
  done <<'EOF'
OLD_POSTGRESQL_ENABLED postgresql-enabled not-found
TRANSACTION_MODE transaction-mode install
UPGRADE_SOURCE_SHA256 upgrade-source-sha256
UPGRADE_SOURCE_HEAD upgrade-source-head
UPGRADE_MANIFEST_SHA256 upgrade-manifest-sha256
UPGRADE_CONFIG_SHA256 upgrade-config-sha256
UPGRADE_FINAL_CONFIG_SHA256 upgrade-final-config-sha256
UPGRADE_POOL_ID upgrade-pool-id mflex
UPGRADE_HOLD_MINIMUM upgrade-hold-minimum
UPGRADE_FB_ENABLED upgrade-fb-enabled false
UPGRADE_EXPECTED_POOL_IDS upgrade-expected-pool-ids
UPGRADE_STARTED_EPOCH upgrade-started-epoch
UPGRADE_BALANCE_SNAPSHOT_SHA256 upgrade-balance-snapshot-sha256
UPGRADE_PAYOUT_CYCLE_BASELINE upgrade-payout-cycle-baseline
OLD_POSTGRESQL_ACTIVE postgresql-active inactive
OLD_MININGCORE_ENABLED miningcore-enabled not-found
OLD_MININGCORE_ACTIVE miningcore-active inactive
OLD_MULTIFLEX_ENABLED multiflex-enabled not-found
OLD_MULTIFLEX_ACTIVE multiflex-active inactive
OLD_MAINTENANCE_TIMER_ENABLED maintenance-timer-enabled not-found
OLD_MAINTENANCE_TIMER_ACTIVE maintenance-timer-active inactive
OLD_FAIL2BAN_ENABLED fail2ban-enabled not-found
OLD_FAIL2BAN_ACTIVE fail2ban-active inactive
OLD_JOURNALD_ENABLED journald-enabled not-found
OLD_JOURNALD_ACTIVE journald-active inactive
OLD_UFW_ENABLED ufw-enabled not-found
OLD_UFW_ACTIVE ufw-active inactive
OLD_MININGCORE_LINK old-miningcore-link
OLD_MININGCORE_LEGACY old-miningcore-legacy
OLD_MULTIFLEX_LINK old-multiflex-link
OLD_MULTIFLEX_LEGACY old-multiflex-legacy
PENDING_MININGCORE_RELEASE pending-miningcore-release
PENDING_MULTIFLEX_RELEASE pending-multiflex-release
RELEASES_ACTIVATED releases-activated false
WEBUI_STATE webui-state not-started
WEBUI_DOMAIN webui-domain
WEBUI_ROOT webui-root /var/www/miningcore-webui
CREATED_MININGCORE_USER created-miningcore-user
CREATED_MULTIFLEX_USER created-multiflex-user
CREATED_POSTGRES_ROLE created-postgres-role
CREATED_POSTGRES_DATABASE created-postgres-database
ACTIVE_BUILD_USER active-build-user
ACTIVE_BUILD_ROOT active-build-root
CREATED_BUILD_USER created-build-user
POSTGRES_SCHEMA_STATE_CAPTURED postgres-schema-state-captured false
POSTGRES_MIGRATION_PENDING postgres-migration-pending false
POSTGRES_SCHEMA_COMMITTED postgres-schema-committed false
AUXPOW_MIGRATION_APPLIED auxpow-migration-applied false
AUDIT_MIGRATION_APPLIED audit-migration-applied false
SCHEMA_ROLLBACK_DB schema-rollback-db
PRE_AUX_TABLE pre-aux-table
PRE_AUX_POOL_INDEX pre-aux-pool-index
PRE_AUX_RECOVERY_INDEX pre-aux-recovery-index
PRE_AUX_ACTIVE_BLOCK_INDEX pre-aux-active-block-index
PRE_AUX_PARENT_COLUMN pre-aux-parent-column
PRE_AUX_PARENT_NOT_NULL pre-aux-parent-not-null
PRE_AUX_CHAIN_COLUMN pre-aux-chain-column
PRE_AUX_CHAIN_NOT_NULL pre-aux-chain-not-null
PRE_AUX_CHAIN_ID_COLUMN pre-aux-chain-id-column
PRE_AUX_CHAIN_ID_NOT_NULL pre-aux-chain-id-not-null
PRE_AUX_NETWORK_ID_COLUMN pre-aux-network-id-column
PRE_AUX_NETWORK_ID_NOT_NULL pre-aux-network-id-not-null
PRE_AUX_DAEMON_ID_COLUMN pre-aux-daemon-id-column
PRE_AUX_DAEMON_ID_NOT_NULL pre-aux-daemon-id-not-null
PRE_AUX_PAYLOAD_COLUMN pre-aux-payload-column
PRE_AUX_PAYLOAD_NOT_NULL pre-aux-payload-not-null
PRE_AUX_PAYLOAD_HASH_COLUMN pre-aux-payload-hash-column
PRE_AUX_PAYLOAD_HASH_NOT_NULL pre-aux-payload-hash-not-null
PRE_AUX_OPERATION_KEY_COLUMN pre-aux-operation-key-column
PRE_AUX_OPERATION_KEY_NOT_NULL pre-aux-operation-key-not-null
PRE_AUX_OPERATION_KEY_UNIQUE pre-aux-operation-key-unique
PRE_AUX_BLOCK_HASH_UNIQUE pre-aux-block-hash-unique
PRE_AUX_OPERATION_KEY_CHECK pre-aux-operation-key-check
PRE_AUX_REWARD_KEY_CHECK pre-aux-reward-key-check
PRE_AUX_CLAIM_CHECK pre-aux-claim-check
PRE_AUX_CHAIN_ID_CHECK pre-aux-chain-id-check
PRE_AUX_REWARD_KEY_COLUMN pre-aux-reward-key-column
PRE_AUX_REWARD_KEY_NOT_NULL pre-aux-reward-key-not-null
PRE_AUX_CLAIM_OWNER_COLUMN pre-aux-claim-owner-column
PRE_AUX_CLAIM_EXPIRES_COLUMN pre-aux-claim-expires-column
PRE_AUX_CLAIM_GENERATION_COLUMN pre-aux-claim-generation-column
PRE_PAYOUT_CYCLES_TABLE pre-payout-cycles-table
PRE_OUTBOX_TABLE pre-outbox-table
PRE_OUTBOX_POOL_INDEX pre-outbox-pool-index
PRE_OUTBOX_STATUS_INDEX pre-outbox-status-index
PRE_OUTBOX_OPEN_INDEX pre-outbox-open-index
PRE_AUDIT_TABLE pre-audit-table
PRE_AUDIT_INDEX pre-audit-index
MFLEX_POOL_ADDRESS mflex-pool-address
MFLEX_POOL_WALLET_NAME mflex-pool-wallet-name poolwallet
EOF
}

capture_unit_state() {
  local unit="$1" prefix="$2" enabled active key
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
  printf -v "${prefix}_ENABLED" '%s' "$enabled"
  printf -v "${prefix}_ACTIVE" '%s' "$active"
  key="${prefix#OLD_}"
  key="${key,,}"
  key="${key//_/-}"
  record_transaction_state "$key-enabled" "$enabled"
  record_transaction_state "$key-active" "$active"
}

snapshot_ufw_state() {
  local command unsafe
  for command in iptables-save ip6tables-save iptables-restore ip6tables-restore; do
    command -v "$command" >/dev/null || {
      echo "$command is required for exact UFW runtime rollback" >&2
      return 1
    }
  done
  iptables-save > "$INSTALL_TRANSACTION_DIR/iptables.rules"
  ip6tables-save > "$INSTALL_TRANSACTION_DIR/ip6tables.rules"
  sync -f -- "$INSTALL_TRANSACTION_DIR/iptables.rules"
  sync -f -- "$INSTALL_TRANSACTION_DIR/ip6tables.rules"
  if [[ -L /etc/ufw ]]; then
    echo "/etc/ufw must not be a symbolic link" >&2
    return 1
  fi
  if [[ -e /etc/ufw ]]; then
    [[ -d /etc/ufw ]] || { echo "/etc/ufw must be a directory" >&2; return 1; }
    unsafe="$(find /etc/ufw -xdev \( -xtype l -o \( -type f -links +1 \) \) -print -quit)"
    [[ -z "$unsafe" ]] || { echo "Unsafe UFW backup entry: $unsafe" >&2; return 1; }
    tar --acls --xattrs --xattrs-include='*' --numeric-owner --selinux \
      -cpf "$INSTALL_TRANSACTION_DIR/ufw.tar" -C /etc ufw
    : > "$INSTALL_TRANSACTION_DIR/ufw.exists"
    sync -f -- "$INSTALL_TRANSACTION_DIR/ufw.tar"
    sync -f -- "$INSTALL_TRANSACTION_DIR/ufw.exists"
  fi
  sync -f -- "$INSTALL_TRANSACTION_DIR"
}

restore_ufw_state() {
  local stage displaced="/etc/.ufw.rollback-old.$$"
  if [[ -e "$INSTALL_TRANSACTION_DIR/ufw.exists" ]]; then
    stage="$(mktemp -d -p /etc .ufw.rollback.XXXXXXXX)"
    tar --acls --xattrs --xattrs-include='*' --numeric-owner --selinux \
      -xpf "$INSTALL_TRANSACTION_DIR/ufw.tar" -C "$stage"
    [[ -d "$stage/ufw" && ! -L "$stage/ufw" ]] || return 1
    if [[ -e /etc/ufw || -L /etc/ufw ]]; then
      mv -T -- /etc/ufw "$displaced" || return 1
    fi
    mv -T -- "$stage/ufw" /etc/ufw || return 1
    rm -rf -- "$stage" "$displaced"
  else
    rm -rf -- /etc/ufw
  fi
  iptables-restore < "$INSTALL_TRANSACTION_DIR/iptables.rules"
  ip6tables-restore < "$INSTALL_TRANSACTION_DIR/ip6tables.rules"
}

capture_service_directory_states() {
  local path index=0 uid gid mode

  for path in "${SERVICE_DIRECTORY_PATHS[@]}"; do
    if [[ -L "$path" || ( -e "$path" && ! -d "$path" ) ]]; then
      echo "Service directory must be a real directory or absent: $path" >&2
      return 1
    fi
    if [[ -d "$path" ]]; then
      read -r uid gid mode < <(stat -c '%u %g %a' -- "$path")
      printf '%s %s %s\n' "$uid" "$gid" "$mode" > "$INSTALL_TRANSACTION_DIR/service-dir-$index.meta"
      sync -f -- "$INSTALL_TRANSACTION_DIR/service-dir-$index.meta"
    else
      : > "$INSTALL_TRANSACTION_DIR/service-dir-$index.absent"
      sync -f -- "$INSTALL_TRANSACTION_DIR/service-dir-$index.absent"
    fi
    ((index += 1))
  done
}

restore_service_directory_states() {
  local path index=0 uid gid mode

  for path in "${SERVICE_DIRECTORY_PATHS[@]}"; do
    if [[ -e "$INSTALL_TRANSACTION_DIR/service-dir-$index.meta" ]]; then
      if [[ -L "$path" || ! -d "$path" ]]; then
        echo "Rollback cannot restore redirected or missing service directory $path" >&2
        return 1
      fi
      read -r uid gid mode < "$INSTALL_TRANSACTION_DIR/service-dir-$index.meta"
      chown "$uid:$gid" -- "$path"
      chmod "$mode" -- "$path"
    elif [[ -e "$INSTALL_TRANSACTION_DIR/service-dir-$index.absent" ]]; then
      if [[ -L "$path" ]]; then
        echo "Rollback refuses created-directory symlink $path" >&2
        return 1
      fi
      if [[ -e "$path" ]]; then
        [[ -d "$path" ]] || { echo "Rollback expected a directory at $path" >&2; return 1; }
        rm -rf --one-file-system -- "$path"
        sync -f -- "${path%/*}"
      fi
    fi
    ((index += 1))
  done
}

begin_install_transaction() {
  local path index=0 tar_help schema_variable schema_key

  if [[ -L "$INSTALL_TRANSACTION_ROOT" ||
        ( -e "$INSTALL_TRANSACTION_ROOT" && ! -d "$INSTALL_TRANSACTION_ROOT" ) ]]; then
    echo "Unsafe installer transaction root: $INSTALL_TRANSACTION_ROOT" >&2
    exit 1
  fi
  install -d -o root -g root -m 0700 "$INSTALL_TRANSACTION_ROOT"
  cleanup_discarded_install_journals
  if [[ -e "$INSTALL_TRANSACTION_DIR" || -L "$INSTALL_TRANSACTION_DIR" ||
        -e "$INSTALL_COMMITTED_DIR" || -L "$INSTALL_COMMITTED_DIR" ||
        -e "$INSTALL_START_PENDING" || -L "$INSTALL_START_PENDING" ]]; then
    echo "Incomplete prior installation or committed-start transaction found; run --recover first" >&2
    exit 1
  fi
  install -d -o root -g root -m 0700 "$INSTALL_TRANSACTION_DIR"
  sync -f -- "$INSTALL_TRANSACTION_ROOT"
  INSTALL_TRANSACTION_ACTIVE=initializing
  record_transaction_state phase initializing
  set_transaction_state JOURNAL_FORMAT_VERSION journal-format-version 2
  tar_help="$(tar --help)"
  if ! grep -q -- '--acls' <<<"$tar_help" ||
     ! grep -q -- '--xattrs' <<<"$tar_help" ||
     ! grep -q -- '--selinux' <<<"$tar_help"; then
    echo "GNU tar ACL/xattr/SELinux support is required for exact transaction backups" >&2
    return 1
  fi
  initialize_transaction_paths
  for path in "${TRANSACTION_PATHS[@]}"; do
    if [[ -L "$path" ]]; then
      echo "Refusing transaction backup of symbolic link $path" >&2
      return 1
    fi
    if [[ -e "$path" ]]; then
      if [[ ! -f "$path" ]] || [[ "$(stat -c '%h' -- "$path")" != 1 ]]; then
        echo "Refusing transaction backup of unsafe path $path" >&2
        return 1
      fi
      tar --acls --xattrs --xattrs-include='*' --numeric-owner --selinux \
        -cpf "$INSTALL_TRANSACTION_DIR/$index.tar" -C "${path%/*}" "${path##*/}"
      : > "$INSTALL_TRANSACTION_DIR/$index.exists"
      sync -f -- "$INSTALL_TRANSACTION_DIR/$index.tar"
      sync -f -- "$INSTALL_TRANSACTION_DIR/$index.exists"
    fi
    ((index += 1))
  done
  capture_service_directory_states
  snapshot_ufw_state
  capture_unit_state postgresql OLD_POSTGRESQL
  capture_unit_state miningcore OLD_MININGCORE
  capture_unit_state multiflexd OLD_MULTIFLEX
  capture_unit_state aalnase-pool-maintenance.timer OLD_MAINTENANCE_TIMER
  capture_unit_state fail2ban OLD_FAIL2BAN
  capture_unit_state systemd-journald OLD_JOURNALD
  capture_unit_state ufw OLD_UFW
  set_transaction_state OLD_MININGCORE_LINK old-miningcore-link ""
  set_transaction_state TRANSACTION_MODE transaction-mode install
  set_transaction_state UPGRADE_SOURCE_SHA256 upgrade-source-sha256 ""
  set_transaction_state UPGRADE_SOURCE_HEAD upgrade-source-head ""
  set_transaction_state UPGRADE_MANIFEST_SHA256 upgrade-manifest-sha256 ""
  set_transaction_state UPGRADE_CONFIG_SHA256 upgrade-config-sha256 ""
  set_transaction_state UPGRADE_FINAL_CONFIG_SHA256 upgrade-final-config-sha256 ""
  set_transaction_state UPGRADE_POOL_ID upgrade-pool-id mflex
  set_transaction_state UPGRADE_HOLD_MINIMUM upgrade-hold-minimum ""
  set_transaction_state UPGRADE_FB_ENABLED upgrade-fb-enabled false
  set_transaction_state UPGRADE_EXPECTED_POOL_IDS upgrade-expected-pool-ids ""
  set_transaction_state UPGRADE_STARTED_EPOCH upgrade-started-epoch ""
  set_transaction_state UPGRADE_BALANCE_SNAPSHOT_SHA256 upgrade-balance-snapshot-sha256 ""
  set_transaction_state UPGRADE_PAYOUT_CYCLE_BASELINE upgrade-payout-cycle-baseline ""
  set_transaction_state OLD_MININGCORE_LEGACY old-miningcore-legacy ""
  set_transaction_state OLD_MULTIFLEX_LINK old-multiflex-link ""
  set_transaction_state OLD_MULTIFLEX_LEGACY old-multiflex-legacy ""
  set_transaction_state PENDING_MININGCORE_RELEASE pending-miningcore-release ""
  set_transaction_state PENDING_MULTIFLEX_RELEASE pending-multiflex-release ""
  set_transaction_state RELEASES_ACTIVATED releases-activated false
  set_transaction_state WEBUI_STATE webui-state not-started
  set_transaction_state WEBUI_DOMAIN webui-domain ""
  set_transaction_state WEBUI_ROOT webui-root /var/www/miningcore-webui
  set_transaction_state CREATED_MININGCORE_USER created-miningcore-user ""
  set_transaction_state CREATED_MULTIFLEX_USER created-multiflex-user ""
  set_transaction_state CREATED_POSTGRES_ROLE created-postgres-role ""
  set_transaction_state CREATED_POSTGRES_DATABASE created-postgres-database ""
  set_transaction_state ACTIVE_BUILD_USER active-build-user ""
  set_transaction_state ACTIVE_BUILD_ROOT active-build-root ""
  set_transaction_state CREATED_BUILD_USER created-build-user ""
  set_transaction_state POSTGRES_SCHEMA_STATE_CAPTURED postgres-schema-state-captured false
  set_transaction_state POSTGRES_MIGRATION_PENDING postgres-migration-pending false
  set_transaction_state POSTGRES_SCHEMA_COMMITTED postgres-schema-committed false
  set_transaction_state AUXPOW_MIGRATION_APPLIED auxpow-migration-applied false
  set_transaction_state AUDIT_MIGRATION_APPLIED audit-migration-applied false
  set_transaction_state SCHEMA_ROLLBACK_DB schema-rollback-db ""
  for schema_variable in \
      PRE_AUX_TABLE PRE_AUX_POOL_INDEX PRE_AUX_RECOVERY_INDEX PRE_AUX_ACTIVE_BLOCK_INDEX \
      PRE_AUX_PARENT_COLUMN PRE_AUX_PARENT_NOT_NULL \
      PRE_AUX_CHAIN_COLUMN PRE_AUX_CHAIN_NOT_NULL \
      PRE_AUX_CHAIN_ID_COLUMN PRE_AUX_CHAIN_ID_NOT_NULL \
      PRE_AUX_NETWORK_ID_COLUMN PRE_AUX_NETWORK_ID_NOT_NULL \
      PRE_AUX_DAEMON_ID_COLUMN PRE_AUX_DAEMON_ID_NOT_NULL \
      PRE_AUX_PAYLOAD_COLUMN PRE_AUX_PAYLOAD_NOT_NULL \
      PRE_AUX_PAYLOAD_HASH_COLUMN PRE_AUX_PAYLOAD_HASH_NOT_NULL \
      PRE_AUX_OPERATION_KEY_COLUMN PRE_AUX_OPERATION_KEY_NOT_NULL \
      PRE_AUX_OPERATION_KEY_UNIQUE PRE_AUX_BLOCK_HASH_UNIQUE \
      PRE_AUX_OPERATION_KEY_CHECK PRE_AUX_REWARD_KEY_CHECK PRE_AUX_CLAIM_CHECK PRE_AUX_CHAIN_ID_CHECK \
      PRE_AUX_REWARD_KEY_COLUMN PRE_AUX_REWARD_KEY_NOT_NULL \
      PRE_AUX_CLAIM_OWNER_COLUMN PRE_AUX_CLAIM_EXPIRES_COLUMN PRE_AUX_CLAIM_GENERATION_COLUMN \
      PRE_PAYOUT_CYCLES_TABLE \
      PRE_OUTBOX_TABLE PRE_OUTBOX_POOL_INDEX PRE_OUTBOX_STATUS_INDEX PRE_OUTBOX_OPEN_INDEX \
      PRE_AUDIT_TABLE PRE_AUDIT_INDEX; do
    schema_key="${schema_variable,,}"
    schema_key="${schema_key//_/-}"
    set_transaction_state "$schema_variable" "$schema_key" ""
  done
  set_transaction_state MFLEX_POOL_ADDRESS mflex-pool-address ""
  set_transaction_state MFLEX_POOL_WALLET_NAME mflex-pool-wallet-name poolwallet
  sync -f -- "$INSTALL_TRANSACTION_DIR"
  INSTALL_TRANSACTION_ACTIVE=true
  record_transaction_state phase active
  trap 'rollback_install_transaction $?' EXIT ERR
  trap 'rollback_install_transaction 130' INT
  trap 'rollback_install_transaction 143' TERM
}

install_transaction_inhibitors() {
  local unit
  for unit in miningcore.service multiflexd.service aalnase-pool-maintenance.timer; do
    ensure_secure_root_directory "/etc/systemd/system/$unit.d" 0755
    if [[ "$unit" == multiflexd.service ]]; then
      render_managed_file "/etc/systemd/system/$unit.d/00-installer-transaction.conf" root root 0644 <<'EOF'
[Unit]
ConditionPathExists=!/var/lib/aalnase-pool-installer/transaction
EOF
    else
      render_managed_file "/etc/systemd/system/$unit.d/00-installer-transaction.conf" root root 0644 <<'EOF'
[Unit]
ConditionPathExists=!/var/lib/aalnase-pool-installer/transaction
ConditionPathExists=!/var/lib/aalnase-pool-installer/start-pending
EOF
    fi
  done
  systemctl daemon-reload
}

stop_pool_services_for_transaction() {
  local unit
  for unit in aalnase-pool-maintenance.timer miningcore.service multiflexd.service; do
    if systemctl cat "$unit" >/dev/null 2>&1; then
      systemctl stop "$unit"
    fi
  done
}

activate_release_link() {
  local link="$1"
  local release="$2"
  local name="$3"
  local temporary="/opt/.${name}.$$.tmp"

  case "$name" in
    miningcore)
      if [[ -L "$link" ]]; then
        set_transaction_state OLD_MININGCORE_LINK old-miningcore-link "$(readlink -- "$link")"
      elif [[ -e "$link" ]]; then
        set_transaction_state OLD_MININGCORE_LEGACY old-miningcore-legacy \
          "/opt/miningcore-releases/legacy.$(date +%Y%m%d%H%M%S).$$"
        mv -T -- "$link" "$OLD_MININGCORE_LEGACY"
        sync -f -- /opt
      fi
      ;;
    multiflexcoin)
      if [[ -L "$link" ]]; then
        set_transaction_state OLD_MULTIFLEX_LINK old-multiflex-link "$(readlink -- "$link")"
      elif [[ -e "$link" ]]; then
        set_transaction_state OLD_MULTIFLEX_LEGACY old-multiflex-legacy \
          "/opt/multiflexcoin-releases/legacy.$(date +%Y%m%d%H%M%S).$$"
        mv -T -- "$link" "$OLD_MULTIFLEX_LEGACY"
        sync -f -- /opt
      fi
      ;;
  esac
  ln -s -- "$release" "$temporary"
  mv -fT -- "$temporary" "$link"
  sync -f -- "${link%/*}"
  [[ "$(readlink -f -- "$link")" == "$release" ]]
}

activate_pending_releases() {
  set_transaction_state RELEASES_ACTIVATED releases-activated true
  if [[ -n "$PENDING_MININGCORE_RELEASE" ]]; then
    activate_release_link /opt/miningcore "$PENDING_MININGCORE_RELEASE" miningcore
  fi
  if [[ -n "$PENDING_MULTIFLEX_RELEASE" ]]; then
    activate_release_link /opt/multiflexcoin "$PENDING_MULTIFLEX_RELEASE" multiflexcoin
  fi
}

restore_release_link() {
  local link="$1"
  local old_link="$2"
  local old_legacy="$3"
  local temporary="${link%/*}/.${link##*/}.rollback.$$.tmp"

  if [[ -n "$old_link" ]]; then
    ln -s -- "$old_link" "$temporary"
    mv -fT -- "$temporary" "$link"
  elif [[ -n "$old_legacy" ]]; then
    if [[ ! -e "$old_legacy" ]]; then
      if [[ -d "$link" && ! -L "$link" ]]; then
        # A prior recovery already completed this move before another rollback
        # step failed. Treat the durable legacy directory as restored.
        sync -f -- "${link%/*}"
        return 0
      fi
      echo "Legacy release rollback source is missing: $old_legacy" >&2
      return 1
    fi
    if [[ -L "$old_legacy" || ! -d "$old_legacy" ]]; then
      echo "Legacy release rollback source is unsafe: $old_legacy" >&2
      return 1
    fi
    if [[ -e "$link" && ! -L "$link" ]]; then
      echo "Legacy release rollback target is unsafe: $link" >&2
      return 1
    fi
    # GNU mv -fT cannot replace the activated symlink with a directory.
    # Removing the symlink first is fail-closed and recovery-idempotent: a
    # crash before the move leaves old_legacy available for the next recovery.
    rm -f -- "$link"
    mv -T -- "$old_legacy" "$link"
  else
    rm -f -- "$link"
  fi
  sync -f -- "${link%/*}"
}

remove_pending_release() {
  local release="${1:-}" root="$2"
  [[ -z "$release" ]] && return 0
  if [[ "$release" != "$root"/.staging.* || -L "$release" ]]; then
    echo "Rollback refuses unsafe pending release path: $release" >&2
    return 1
  fi
  # A previous rollback may have durably removed the staging directory before
  # another restore step failed. Retrying recovery must not reinterpret that
  # completed deletion as an unsafe path.
  [[ ! -e "$release" ]] && return 0
  if [[ ! -d "$release" ]]; then
    echo "Rollback refuses unsafe pending release path: $release" >&2
    return 1
  fi
  rm -rf --one-file-system -- "$release"
}

restore_unit_state() {
  local unit="$1" was_enabled="$2" was_active="$3"
  local failed=false

  if [[ "$was_enabled" == not-found ]]; then
    if systemctl cat "$unit" >/dev/null 2>&1; then
      systemctl disable "$unit" || failed=true
      systemctl stop "$unit" || failed=true
    fi
    [[ "$failed" == false ]]
    return
  fi
  if ! systemctl cat "$unit" >/dev/null 2>&1; then
    echo "Rollback cannot restore missing unit $unit" >&2
    return 1
  fi

  case "$was_enabled" in
    enabled) systemctl disable "$unit" || failed=true; systemctl enable "$unit" || failed=true ;;
    enabled-runtime) systemctl disable "$unit" || failed=true; systemctl enable --runtime "$unit" || failed=true ;;
    disabled) systemctl disable "$unit" || failed=true ;;
    static) : ;;
    *) echo "Rollback received unsupported systemd enablement state for $unit" >&2; failed=true ;;
  esac
  case "$was_active" in
    active) systemctl start "$unit" || failed=true ;;
    inactive) systemctl stop "$unit" || failed=true ;;
    *) echo "Rollback received unsupported systemd active state for $unit" >&2; failed=true ;;
  esac

  [[ "$failed" == false ]]
}

remove_created_postgres_objects() {
  local failed=false

  if [[ -n "${CREATED_POSTGRES_DATABASE:-}" ]]; then
    sudo -u postgres dropdb --force --if-exists -- "$CREATED_POSTGRES_DATABASE" || failed=true
  fi
  if [[ "$failed" == false && -n "${CREATED_POSTGRES_ROLE:-}" ]]; then
    sudo -u postgres psql -v ON_ERROR_STOP=1 -v db_user="$CREATED_POSTGRES_ROLE" <<'SQL' || failed=true
SELECT format('DROP ROLE %I', :'db_user')
WHERE EXISTS (SELECT FROM pg_roles WHERE rolname = :'db_user')\gexec
SQL
  fi

  [[ "$failed" == false ]]
}

remove_created_service_users() {
  local failed=false user

  for user in "${CREATED_MULTIFLEX_USER:-}" "${CREATED_MININGCORE_USER:-}"; do
    [[ -z "$user" ]] && continue
    if id -u "$user" >/dev/null 2>&1; then
      userdel "$user" || failed=true
    fi
  done

  [[ "$failed" == false ]]
}

rollback_nested_webui_transaction() {
  local child="$INSTALL_TRANSACTION_DIR/webui"
  local cleanup="$INSTALL_TRANSACTION_DIR/.transaction-cleanup"

  case "${WEBUI_STATE:-missing}" in
    not-started|rolled-back)
      return 0
      ;;
    starting|active) ;;
    *)
      echo "Invalid nested WebUI lifecycle state: ${WEBUI_STATE:-missing}" >&2
      return 1
      ;;
  esac

  if [[ -e "$child" || -L "$child" ]]; then
    if [[ -L "$child" || ! -d "$child" ||
          "$(stat -c '%u:%a' -- "$child")" != 0:700 ]]; then
      echo "Nested WebUI rollback journal is unsafe" >&2
      return 1
    fi
    WEBUI_DOMAIN="$WEBUI_DOMAIN" WEBUI_ROOT="$WEBUI_ROOT" \
      WEBUI_TRANSACTION_OWNER=parent WEBUI_TRANSACTION_DIR="$child" \
      bash "$REPO_ROOT/contrib/install/install-webui-static.sh" --rollback || return 1
    set_transaction_state WEBUI_STATE webui-state rolled-back
    return
  fi

  if [[ -e "$cleanup" || -L "$cleanup" ]]; then
    if [[ -L "$cleanup" || ! -d "$cleanup" ||
          "$(stat -c '%u:%a' -- "$cleanup")" != 0:700 ]]; then
      echo "Nested WebUI rollback completion marker is unsafe" >&2
      return 1
    fi
    # The child atomically moved its journal here after restoring all state.
    # Retain it until the parent journal is retired, and durably record that a
    # repeated parent rollback must not require the child journal again.
    set_transaction_state WEBUI_STATE webui-state rolled-back
    return
  fi

  if [[ "$WEBUI_STATE" == starting ]]; then
    # The child creates and fsyncs its journal before any external side effect.
    # No child journal therefore proves that preparation never became active.
    set_transaction_state WEBUI_STATE webui-state rolled-back
    return
  fi

  echo "Active nested WebUI rollback journal is missing" >&2
  return 1
}

rollback_install_transaction() {
  local status="${1:-1}"
  local outcome="${2:-Installation failed}"
  local path index=0 restore_dir candidate
  local rollback_failed=false release_restore_failed=false

  trap - EXIT ERR INT TERM
  INSTALL_TRANSACTION_ACTIVE=false
  set +e
  if [[ "${POSTGRES_SCHEMA_COMMITTED:-false}" == true ]]; then
    cleanup_active_build_identity || true
    systemctl stop miningcore >/dev/null 2>&1 || true
    systemctl stop multiflexd >/dev/null 2>&1 || true
    record_transaction_state phase forward-recovery || true
    echo "$outcome after the PostgreSQL forward-only fence; no automatic rollback was attempted. Run this installer with --recover." >&2
    exit "$status"
  fi
  cleanup_active_build_identity || rollback_failed=true
  if [[ "${RELEASES_ACTIVATED:-false}" == true ]]; then
    if [[ -n "${PENDING_MININGCORE_RELEASE:-}" ]]; then
      systemctl stop miningcore >/dev/null 2>&1 || rollback_failed=true
      restore_release_link /opt/miningcore "${OLD_MININGCORE_LINK:-}" "${OLD_MININGCORE_LEGACY:-}" || {
        rollback_failed=true
        release_restore_failed=true
      }
    fi
    if [[ -n "${PENDING_MULTIFLEX_RELEASE:-}" ]]; then
      systemctl stop multiflexd >/dev/null 2>&1 || rollback_failed=true
      restore_release_link /opt/multiflexcoin "${OLD_MULTIFLEX_LINK:-}" "${OLD_MULTIFLEX_LEGACY:-}" || {
        rollback_failed=true
        release_restore_failed=true
      }
    fi
  fi
  rollback_nested_webui_transaction || rollback_failed=true
  if [[ "$release_restore_failed" == false ]]; then
    remove_pending_release "${PENDING_MININGCORE_RELEASE:-}" /opt/miningcore-releases || rollback_failed=true
    remove_pending_release "${PENDING_MULTIFLEX_RELEASE:-}" /opt/multiflexcoin-releases || rollback_failed=true
  else
    echo "Pending releases retained because an active release could not be restored" >&2
  fi
  for path in "${TRANSACTION_PATHS[@]:-}"; do
    if [[ -e "$INSTALL_TRANSACTION_DIR/$index.exists" ]]; then
      restore_dir="$(mktemp -d -p "${path%/*}" ".${path##*/}.rollback.XXXXXXXX")" || rollback_failed=true
      tar --acls --xattrs --xattrs-include='*' --numeric-owner --selinux \
        -xpf "$INSTALL_TRANSACTION_DIR/$index.tar" -C "$restore_dir" || rollback_failed=true
      candidate="$restore_dir/${path##*/}"
      publish_managed_file "$candidate" "$path" || rollback_failed=true
      rm -rf -- "$restore_dir" || rollback_failed=true
    else
      if [[ -L "$path" ]]; then
        echo "Rollback refuses dangling or redirected managed target $path" >&2
        rollback_failed=true
      elif [[ -e "$path" ]]; then
        if [[ ! -f "$path" || "$(stat -c '%h' -- "$path")" != 1 ]]; then
          echo "Rollback refuses unsafe managed target $path" >&2
          rollback_failed=true
        else
          rm -f -- "$path" || rollback_failed=true
        fi
      else
        rm -f -- "$path" || rollback_failed=true
      fi
    fi
    ((index += 1))
  done
  systemctl daemon-reload || rollback_failed=true
  sysctl --system >/dev/null || rollback_failed=true
  rollback_existing_postgres_schema || rollback_failed=true
  remove_created_postgres_objects || rollback_failed=true
  restore_unit_state postgresql "${OLD_POSTGRESQL_ENABLED:-not-found}" "${OLD_POSTGRESQL_ACTIVE:-inactive}" || rollback_failed=true
  restore_unit_state multiflexd "${OLD_MULTIFLEX_ENABLED:-not-found}" "${OLD_MULTIFLEX_ACTIVE:-inactive}" || rollback_failed=true
  restore_unit_state miningcore "${OLD_MININGCORE_ENABLED:-not-found}" "${OLD_MININGCORE_ACTIVE:-inactive}" || rollback_failed=true
  restore_unit_state aalnase-pool-maintenance.timer "${OLD_MAINTENANCE_TIMER_ENABLED:-not-found}" "${OLD_MAINTENANCE_TIMER_ACTIVE:-inactive}" || rollback_failed=true
  restore_unit_state fail2ban "${OLD_FAIL2BAN_ENABLED:-not-found}" "${OLD_FAIL2BAN_ACTIVE:-inactive}" || rollback_failed=true
  restore_unit_state systemd-journald "${OLD_JOURNALD_ENABLED:-not-found}" "${OLD_JOURNALD_ACTIVE:-inactive}" || rollback_failed=true
  restore_unit_state ufw "${OLD_UFW_ENABLED:-not-found}" "${OLD_UFW_ACTIVE:-inactive}" || rollback_failed=true
  restore_service_directory_states || rollback_failed=true
  remove_created_service_users || rollback_failed=true
  # Restore the exact saved firewall runtime last: starting/stopping UFW or
  # fail2ban can itself mutate iptables/nftables state.
  restore_ufw_state || rollback_failed=true
  if [[ "$rollback_failed" == true ]]; then
    echo "$outcome and rollback was incomplete; manual recovery is required from $INSTALL_TRANSACTION_DIR" >&2
    [[ "$status" == 0 ]] && status=1
  else
    remove_install_start_pending || {
      echo "$outcome but the committed-start inhibitor could not be removed" >&2
      exit 1
    }
    discard_install_journal "$INSTALL_TRANSACTION_DIR" rollback
    echo "$outcome; previous release links, generated files, firewall, and exact service states were restored" >&2
  fi
  exit "$status"
}

publish_install_start_pending() {
  local candidate
  if [[ -e "$INSTALL_START_PENDING" || -L "$INSTALL_START_PENDING" ]]; then
    echo "Unsafe pre-existing committed-start inhibitor: $INSTALL_START_PENDING" >&2
    return 1
  fi
  candidate="$(mktemp -p "$INSTALL_TRANSACTION_ROOT" .start-pending.XXXXXXXX)"
  chown root:root "$candidate"
  chmod 0600 "$candidate"
  printf 'committed startup validation pending\n' > "$candidate"
  sync -f -- "$candidate"
  mv -fT -- "$candidate" "$INSTALL_START_PENDING"
  sync -f -- "$INSTALL_TRANSACTION_ROOT"
}

remove_install_start_pending() {
  if [[ ! -e "$INSTALL_START_PENDING" && ! -L "$INSTALL_START_PENDING" ]]; then
    return 0
  fi
  if [[ -L "$INSTALL_START_PENDING" || ! -f "$INSTALL_START_PENDING" ||
        "$(stat -c '%u:%a:%h' -- "$INSTALL_START_PENDING")" != 0:600:1 ]]; then
    echo "Unsafe committed-start inhibitor: $INSTALL_START_PENDING" >&2
    return 1
  fi
  rm -f -- "$INSTALL_START_PENDING"
  sync -f -- "$INSTALL_TRANSACTION_ROOT"
}

discard_install_journal() {
  local source="$1" label="$2" cleanup
  [[ "$source" == "$INSTALL_TRANSACTION_ROOT"/* && "$source" != "$INSTALL_TRANSACTION_ROOT" ]] || return 1
  cleanup="$INSTALL_TRANSACTION_ROOT/.${label}-cleanup"
  [[ ! -e "$cleanup" && ! -L "$cleanup" ]] || return 1
  mv -T -- "$source" "$cleanup"
  sync -f -- "$INSTALL_TRANSACTION_ROOT"
  rm -rf --one-file-system -- "$cleanup"
  sync -f -- "$INSTALL_TRANSACTION_ROOT"
}

cleanup_discarded_install_journals() {
  local cleanup
  for cleanup in \
      "$INSTALL_TRANSACTION_ROOT/.initializing-cleanup" \
      "$INSTALL_TRANSACTION_ROOT/.rollback-cleanup" \
      "$INSTALL_TRANSACTION_ROOT/.committed-cleanup"; do
    if [[ ! -e "$cleanup" && ! -L "$cleanup" ]]; then
      continue
    fi
    if [[ -L "$cleanup" || ! -d "$cleanup" ||
          "$(stat -c '%u:%a' -- "$cleanup")" != 0:700 ]]; then
      echo "Unsafe discarded installer journal: $cleanup" >&2
      return 1
    fi
    rm -rf --one-file-system -- "$cleanup"
    sync -f -- "$INSTALL_TRANSACTION_ROOT"
  done
}

commit_install_transaction() {
  record_transaction_state phase committing
  [[ -z "$PENDING_MININGCORE_RELEASE" ]] || sync_tree_durable "$PENDING_MININGCORE_RELEASE"
  [[ -z "$PENDING_MULTIFLEX_RELEASE" ]] || sync_tree_durable "$PENDING_MULTIFLEX_RELEASE"
  sync -f -- /opt
  if [[ -e "$INSTALL_COMMITTED_DIR" || -L "$INSTALL_COMMITTED_DIR" ]]; then
    echo "Unsafe pre-existing committed installation journal: $INSTALL_COMMITTED_DIR" >&2
    return 1
  fi
  publish_install_start_pending
  mv -T -- "$INSTALL_TRANSACTION_DIR" "$INSTALL_COMMITTED_DIR"
  INSTALL_TRANSACTION_DIR="$INSTALL_COMMITTED_DIR"
  INSTALL_TRANSACTION_ACTIVE=false
  trap - EXIT ERR INT TERM
  sync -f -- "$INSTALL_TRANSACTION_ROOT"
  record_transaction_state phase committed-start-pending
}

continue_forward_install_transaction() {
  [[ "${POSTGRES_SCHEMA_COMMITTED:-false}" == true ]] || {
    echo "Forward recovery requires a durable PostgreSQL schema fence" >&2
    return 1
  }
  record_transaction_state phase schema-forward-pending
  if [[ "${POSTGRES_MIGRATION_PENDING:-false}" == true ]]; then
    upgrade_postgres_schema
  fi
  activate_pending_releases
  commit_install_transaction
  if [[ "$TRANSACTION_MODE" == upgrade ]]; then
    complete_committed_upgrade
  else
    complete_committed_install
  fi
}

recover_install_transaction() {
  local phase
  if [[ -L "$INSTALL_TRANSACTION_ROOT" || ! -d "$INSTALL_TRANSACTION_ROOT" ||
        "$(stat -c '%u:%a' -- "$INSTALL_TRANSACTION_ROOT")" != 0:700 ]]; then
    echo "No safe installer transaction root exists at $INSTALL_TRANSACTION_ROOT" >&2
    exit 1
  fi
  cleanup_discarded_install_journals

  if [[ ( -e "$INSTALL_TRANSACTION_DIR" || -L "$INSTALL_TRANSACTION_DIR" ) &&
        ( -e "$INSTALL_COMMITTED_DIR" || -L "$INSTALL_COMMITTED_DIR" ) ]]; then
    echo "Both active and committed installation journals exist; refusing ambiguous recovery" >&2
    exit 1
  fi

  if [[ -d "$INSTALL_COMMITTED_DIR" && ! -L "$INSTALL_COMMITTED_DIR" ]]; then
    [[ "$(stat -c '%u:%a' -- "$INSTALL_COMMITTED_DIR")" == 0:700 ]] || {
      echo "Unsafe committed installation journal" >&2
      exit 1
    }
    INSTALL_TRANSACTION_DIR="$INSTALL_COMMITTED_DIR"
    phase="$(read_transaction_state phase missing)"
    case "$phase" in
      committing|committed-start-pending|wallet-validated|release-validated|services-starting|\
final-config-pending|final-config-published|final-services-starting|services-started) ;;
      *) echo "Invalid committed installation phase: $phase" >&2; exit 1 ;;
    esac
    initialize_transaction_paths
    load_install_transaction_state
    resume_committed_install
    exit 0
  fi

  if [[ ! -d "$INSTALL_TRANSACTION_DIR" || -L "$INSTALL_TRANSACTION_DIR" ]]; then
    echo "No safe incomplete installation transaction exists" >&2
    exit 1
  fi
  phase="$(read_transaction_state phase missing)"
  if [[ "$phase" == initializing ]]; then
    discard_install_journal "$INSTALL_TRANSACTION_DIR" initializing
    remove_install_start_pending
    echo "Recovery completed; no privileged installation changes had begun" >&2
    exit 0
  fi
  case "$phase" in
    active|committing|recovering|schema-forward-pending|forward-recovery) ;;
    *) echo "Invalid or missing installation transaction phase: $phase" >&2; exit 1 ;;
  esac
  initialize_transaction_paths
  load_install_transaction_state
  if [[ "${POSTGRES_SCHEMA_COMMITTED:-false}" == true ]]; then
    continue_forward_install_transaction
    echo "Recovery completed by continuing forward from the PostgreSQL schema fence" >&2
    exit 0
  fi
  INSTALL_TRANSACTION_ACTIVE=true
  record_transaction_state phase recovering
  rollback_install_transaction 0 "Recovery completed"
}

generate_multiflex_conf() {
  local rpc_user="${MFLEX_RPC_USER:-mflexrpc}"
  local rpc_password="${MFLEX_RPC_PASSWORD:-$(random_secret)}"
  local rpc_port="${MFLEX_RPC_PORT:-26015}"
  local p2p_port="${MFLEX_P2P_PORT:-24200}"
  local zmq_block_port="${MFLEX_ZMQ_BLOCK_PORT:-26016}"
  local zmq_tx_port="${MFLEX_ZMQ_TX_PORT:-26017}"
  local wallet_name="${MFLEX_POOL_WALLET_NAME:-poolwallet}"

  validate_multiflex_config_settings "$rpc_port" "$p2p_port" "$zmq_block_port" \
    "$zmq_tx_port" "$rpc_user" "$rpc_password" "$wallet_name"
  unset MFLEX_RPC_PASSWORD
  MFLEX_RPC_USER="$rpc_user"
  MFLEX_RPC_PORT="$rpc_port"
  MFLEX_P2P_PORT="$p2p_port"
  MFLEX_ZMQ_BLOCK_PORT="$zmq_block_port"
  MFLEX_ZMQ_TX_PORT="$zmq_tx_port"
  MFLEX_POOL_WALLET_NAME="$wallet_name"
  export -n MFLEX_RPC_USER MFLEX_RPC_PORT MFLEX_P2P_PORT \
    MFLEX_ZMQ_BLOCK_PORT MFLEX_ZMQ_TX_PORT MFLEX_POOL_WALLET_NAME

  local config_tmp
  ensure_service_directory /etc/multiflexcoin root multiflex 0750
  config_tmp="$(mktemp -p /etc/multiflexcoin .multiflex.conf.XXXXXX)"
  chmod 0600 "$config_tmp"
  cat > "$config_tmp" <<EOF
server=1
daemon=0
listen=1
port=${p2p_port}
rpcbind=127.0.0.1
rpcallowip=127.0.0.1
rpcport=${rpc_port}
rpcuser=${rpc_user}
rpcpassword=${rpc_password}
zmqpubhashblock=tcp://127.0.0.1:${zmq_block_port}
zmqpubhashtx=tcp://127.0.0.1:${zmq_tx_port}
wallet=${wallet_name}

# Home pools can keep pruning enabled to reduce disk usage. Public pools should
# generally run archival/full nodes.
prune=$([[ "${POOL_MODE}" == "home" ]] && echo 550 || echo 0)
EOF
  chown root:multiflex "$config_tmp"
  chmod 0640 "$config_tmp"
  publish_managed_file "$config_tmp" /etc/multiflexcoin/multiflex.conf
}

read_multiflex_rpc_password() {
  local config=/etc/multiflexcoin/multiflex.conf line key value password="" matches=0
  local uid mode links

  if [[ -L "$config" || ! -f "$config" ]]; then
    echo "Multiflex configuration must be a regular file" >&2
    return 1
  fi
  read -r uid mode links < <(stat -c '%u %a %h' -- "$config")
  if [[ "$uid" != 0 || "$mode" != 640 || "$links" != 1 ]]; then
    echo "Multiflex configuration must be root-owned, mode 0640, and singly linked" >&2
    return 1
  fi
  while IFS= read -r line; do
    key="${line%%=*}"
    value="${line#*=}"
    if [[ "$key" == rpcpassword ]]; then
      password="$value"
      ((matches += 1))
    fi
  done < "$config"
  if (( matches != 1 )); then
    echo "Multiflex configuration must contain exactly one RPC password" >&2
    return 1
  fi
  validate_config_atom MFLEX_RPC_PASSWORD "$password" '^[A-Za-z0-9_./+%:@=-]+$' 16 128
  printf '%s' "$password"
}

generate_miningcore_config() {
  local pool_wallet="${MFLEX_POOL_ADDRESS:-YOUR_MFLEX_POOL_WALLET_ADDRESS}"
  local pool_port="${MININGCORE_POOL_PORT:-3333}"
  local api_address api_rate_disabled api_rate_limit payment_enabled min_diff start_diff max_diff vardiff_target_time vardiff_retarget_time config_tmp
  local db_password mflex_rpc_password

  if [[ "${POOL_MODE}" == "public" ]]; then
    api_address="*"
    api_rate_disabled="false"
    api_rate_limit="${MININGCORE_API_RATE_LIMIT:-300}"
    payment_enabled="true"
    # Target roughly 0.10-0.11 shares/sec for the current small public pool.
    # With VarDiff, targetTime is per worker/connection; 43s keeps the live
    # MFLEX pool around the requested global share-rate at today's worker count.
    min_diff="${MININGCORE_MFLEX_MIN_DIFF:-32768}"
    start_diff="${MININGCORE_MFLEX_START_DIFF:-131072}"
    max_diff="${MININGCORE_MFLEX_MAX_DIFF:-4194304}"
    vardiff_target_time="${MININGCORE_MFLEX_VARDIFF_TARGET_TIME:-43}"
    vardiff_retarget_time="${MININGCORE_MFLEX_VARDIFF_RETARGET_TIME:-120}"
  else
    api_address="127.0.0.1"
    api_rate_disabled="true"
    api_rate_limit="${MININGCORE_API_RATE_LIMIT:-300}"
    payment_enabled="false"
    min_diff=1
    start_diff=16
    max_diff=65536
    vardiff_target_time="${MININGCORE_MFLEX_VARDIFF_TARGET_TIME:-15}"
    vardiff_retarget_time="${MININGCORE_MFLEX_VARDIFF_RETARGET_TIME:-90}"
  fi

  ensure_service_directory /etc/miningcore root miningcore 0750
  config_tmp="$(mktemp -p /etc/miningcore .config.json.XXXXXX)"
  chmod 0600 "$config_tmp"
  db_password="${MININGCORE_DB_PASSWORD:?MININGCORE_DB_PASSWORD is required}"
  mflex_rpc_password="$(read_multiflex_rpc_password)"
  unset MININGCORE_DB_PASSWORD MFLEX_RPC_PASSWORD
  MININGCORE_DB_USER="$MININGCORE_DB_USER" \
  MININGCORE_DB_PASSWORD="$db_password" \
  MININGCORE_DB_NAME="$MININGCORE_DB_NAME" \
  MFLEX_RPC_USER="$MFLEX_RPC_USER" \
  MFLEX_RPC_PASSWORD="$mflex_rpc_password" \
  MFLEX_RPC_PORT="$MFLEX_RPC_PORT" \
  MFLEX_ZMQ_BLOCK_PORT="$MFLEX_ZMQ_BLOCK_PORT" \
  MFLEX_POOL_WALLET_NAME="$MFLEX_POOL_WALLET_NAME" \
  MININGCORE_GENERATED_PAYMENT_ENABLED="$payment_enabled" \
  MININGCORE_GENERATED_API_ADDRESS="$api_address" \
  MININGCORE_GENERATED_API_RATE_DISABLED="$api_rate_disabled" \
  MININGCORE_GENERATED_API_RATE_LIMIT="$api_rate_limit" \
  MININGCORE_GENERATED_POOL_ADDRESS="$pool_wallet" \
  MININGCORE_GENERATED_POOL_PORT="$pool_port" \
  MININGCORE_GENERATED_START_DIFF="$start_diff" \
  MININGCORE_GENERATED_POOL_MODE="$POOL_MODE" \
  MININGCORE_GENERATED_MIN_DIFF="$min_diff" \
  MININGCORE_GENERATED_MAX_DIFF="$max_diff" \
  MININGCORE_GENERATED_VARDIFF_TARGET_TIME="$vardiff_target_time" \
  MININGCORE_GENERATED_VARDIFF_RETARGET_TIME="$vardiff_retarget_time" \
  python3 - "$REPO_ROOT/examples/multiflex_pool.json" "$config_tmp" <<'PY'
import json, os, sys

def env_bool(name):
    value = os.environ[name]
    if value not in ('true', 'false'):
        raise ValueError(f'{name} must be true or false')
    return value == 'true'

def env_int(name, minimum=1, maximum=None):
    raw = os.environ[name]
    if not raw.isascii() or not raw.isdecimal():
        raise ValueError(f'{name} must be an unsigned decimal integer')
    value = int(raw)
    if value < minimum or (maximum is not None and value > maximum):
        raise ValueError(f'{name} is outside the permitted range')
    return value

src, dst = sys.argv[1:]
with open(src) as f:
    data = json.load(f)
# Add the global sections normally expected by Miningcore examples.
data.setdefault('logging', {
    'level': 'info',
    'enableConsoleLog': True,
    'enableConsoleColors': True,
    'logFile': '/var/log/miningcore/miningcore.log',
    'apiLogFile': '/var/log/miningcore/api.log',
    'logBaseDirectory': '/var/log/miningcore',
    'perPoolLogFile': True,
})
data.setdefault('banning', {'manager': 'Integrated', 'banOnJunkReceive': True, 'banOnInvalidShares': False})
data.setdefault('notifications', {'enabled': False})
data['persistence'] = {'postgres': {
    'host': '127.0.0.1',
    'port': 5432,
    'user': os.environ['MININGCORE_DB_USER'],
    'password': os.environ['MININGCORE_DB_PASSWORD'],
    'database': os.environ['MININGCORE_DB_NAME'],
}}
data['paymentProcessing'] = {
    'enabled': env_bool('MININGCORE_GENERATED_PAYMENT_ENABLED'),
    'interval': 600,
    'shareRecoveryFile': '/var/lib/miningcore/recovered-shares.txt',
}
data['api'] = {
    'enabled': True,
    'listenAddress': os.environ['MININGCORE_GENERATED_API_ADDRESS'],
    'port': 4000,
    'metricsIpWhitelist': ['127.0.0.1'],
    'rateLimiting': {
        'disabled': env_bool('MININGCORE_GENERATED_API_RATE_DISABLED'),
        'rules': [{'Endpoint': '*', 'Period': '1s',
            'Limit': env_int('MININGCORE_GENERATED_API_RATE_LIMIT')}],
        'ipWhitelist': ['127.0.0.1', '::1'],
    },
}
pool = data['pools'][0]
pool['id'] = 'mflex'
pool['enabled'] = True
pool['coin'] = 'multiflex'
pool_port = env_int('MININGCORE_GENERATED_POOL_PORT', maximum=65535)
min_diff = env_int('MININGCORE_GENERATED_MIN_DIFF')
start_diff = env_int('MININGCORE_GENERATED_START_DIFF')
max_diff = env_int('MININGCORE_GENERATED_MAX_DIFF')
if not min_diff <= start_diff <= max_diff:
    raise ValueError('generated difficulties must satisfy minDiff <= difficulty <= maxDiff')
pool['address'] = os.environ['MININGCORE_GENERATED_POOL_ADDRESS']
pool['ports'] = {str(pool_port): {
    'listenAddress': '0.0.0.0',
    'difficulty': start_diff,
    'name': f"MFLEX {os.environ['MININGCORE_GENERATED_POOL_MODE']} mining",
    'varDiff': {
        'minDiff': min_diff,
        'maxDiff': max_diff,
        'targetTime': env_int('MININGCORE_GENERATED_VARDIFF_TARGET_TIME'),
        'retargetTime': env_int('MININGCORE_GENERATED_VARDIFF_RETARGET_TIME'),
        'variancePercent': 30,
        'maxDelta': 200000,
    },
}}
pool['daemons'] = [{
  'host': '127.0.0.1',
  'port': env_int('MFLEX_RPC_PORT', maximum=65535),
    'user': os.environ['MFLEX_RPC_USER'],
    'password': os.environ['MFLEX_RPC_PASSWORD'],
    'httpPath': f"/wallet/{os.environ.get('MFLEX_POOL_WALLET_NAME', 'poolwallet')}",
    'zmqBlockNotifySocket': f"tcp://127.0.0.1:{env_int('MFLEX_ZMQ_BLOCK_PORT', maximum=65535)}",
    'zmqBlockNotifyTopic': 'hashblock',
}]
pool['paymentProcessing']['enabled'] = env_bool('MININGCORE_GENERATED_PAYMENT_ENABLED')
# Persist payout intent before invoking the wallet and serialize payout batches.
# Without this explicit opt-in, Bitcoin-family handlers use the legacy direct
# sendmany path even though the outbox schema is installed above.
pool['paymentProcessing']['payoutOutboxEnabled'] = True
# MFLEX is intended to run as a SOLO pool: the miner that finds the block
# receives the block reward. Do not inherit PPLNS defaults from generic examples.
pool['paymentProcessing']['payoutScheme'] = 'SOLO'
pool['paymentProcessing'].pop('payoutSchemeConfig', None)
with open(dst, 'w') as f:
    json.dump(data, f, indent=2)
    f.write('\n')
PY
  install -d -o miningcore -g miningcore /var/lib/miningcore
  chown root:miningcore "$config_tmp"
  chmod 0640 "$config_tmp"
  publish_managed_file "$config_tmp" /etc/miningcore/config.json
  unset MININGCORE_DB_USER MININGCORE_DB_PASSWORD MFLEX_RPC_PASSWORD db_password mflex_rpc_password
}

install_systemd_units() {
  copy_managed_file "$REPO_ROOT/contrib/install/miningcore.service" /etc/systemd/system/miningcore.service root root 0644
  copy_managed_file "$REPO_ROOT/contrib/install/multiflexd.service" /etc/systemd/system/multiflexd.service root root 0644
  systemctl daemon-reload
}

configure_firewall_hardening() {
  echo "Configuring firewall and basic attack protection ..."

  ensure_secure_root_directory /etc/sysctl.d 0755
  render_managed_file /etc/sysctl.d/99-aalnase-pool-hardening.conf root root 0644 <<'EOF'
net.ipv4.tcp_syncookies = 1
net.ipv4.conf.all.rp_filter = 1
net.ipv4.conf.default.rp_filter = 1
net.ipv4.conf.all.accept_redirects = 0
net.ipv4.conf.default.accept_redirects = 0
net.ipv6.conf.all.accept_redirects = 0
net.ipv6.conf.default.accept_redirects = 0
net.ipv4.conf.all.send_redirects = 0
net.ipv4.conf.default.send_redirects = 0
net.ipv4.conf.all.accept_source_route = 0
net.ipv4.conf.default.accept_source_route = 0
net.ipv6.conf.all.accept_source_route = 0
net.ipv6.conf.default.accept_source_route = 0
net.ipv4.icmp_echo_ignore_broadcasts = 1
net.ipv4.icmp_ignore_bogus_error_responses = 1
net.ipv4.tcp_fin_timeout = 15
net.ipv4.tcp_keepalive_time = 600
net.ipv4.tcp_max_syn_backlog = 4096
EOF
  sysctl --system >/dev/null

  ensure_secure_root_directory /etc/fail2ban 0755
  ensure_secure_root_directory /etc/fail2ban/jail.d 0755
  render_managed_file /etc/fail2ban/jail.d/sshd-aalnase.conf root root 0644 <<'EOF'
[sshd]
enabled = true
mode = aggressive
port = ssh
filter = sshd
backend = systemd
maxretry = 5
findtime = 10m
bantime = 1h
EOF
  systemctl enable --now fail2ban >/dev/null
  systemctl restart fail2ban

  # Safe public surface:
  # - SSH is rate-limited so this script does not lock out remote admins.
  # - Stratum mining and MFLEX P2P are public.
  # - MFLEX RPC stays bound to localhost in multiflex.conf and is not opened.
  # - Miningcore API is not opened by default; expose it through a reverse proxy
  #   or set ALLOW_PUBLIC_API=true for a test system that really needs it.
  local ssh_port
  local -a ssh_ports
  mapfile -t ssh_ports < <(ss -H -ltnp | awk '$0 ~ /users:\(\("sshd"/ { n=split($4, a, ":"); print a[n] }' | sort -nu)
  if (( ${#ssh_ports[@]} == 0 )); then
    echo "No active sshd listener found; refusing to change or enable UFW" >&2
    exit 1
  fi
  for ssh_port in "${ssh_ports[@]}"; do
    validate_port_setting SSH_PORT "$ssh_port"
    ufw limit "$ssh_port"/tcp comment "preserved active SSH listener" >/dev/null
  done
  ufw allow "${MININGCORE_POOL_PORT:-3333}"/tcp comment "Miningcore MFLEX stratum mining" >/dev/null
  ufw allow "${MFLEX_P2P_PORT:-24200}"/tcp comment "Multiflex P2P" >/dev/null
  if [[ "${INSTALL_WEBUI:-false}" == "true" ]]; then
    ufw allow 80/tcp comment "HTTP for WebUI and Lets Encrypt" >/dev/null
    ufw allow 443/tcp comment "HTTPS WebUI" >/dev/null
  fi
  if [[ "${ALLOW_PUBLIC_API:-false}" == "true" ]]; then
    ufw allow 4000/tcp comment "Miningcore API - explicitly enabled" >/dev/null
  fi
  ufw --force enable >/dev/null
  ufw status verbose
}


configure_retention_and_maintenance() {
  echo "Configuring log rotation, 30-day retention, and PostgreSQL maintenance ..."

  local retention_days="${POOL_RETENTION_DAYS:-30}"
  local postgres_db="${MININGCORE_DB_NAME:-miningcore}"

  # Miningcore writes normal file logs under /var/log/miningcore. Rotate daily,
  # keep 30 days by default, compress old logs, and use copytruncate so the
  # running process does not need a signal/restart to release file handles.
  ensure_secure_root_directory /etc/logrotate.d 0755
  render_managed_file /etc/logrotate.d/miningcore root root 0644 <<EOF
/var/log/miningcore/*.log {
    daily
    rotate ${retention_days}
    missingok
    notifempty
    compress
    delaycompress
    copytruncate
    create 0640 miningcore miningcore
}
EOF

  # Multiflex Core/Bitcoin-like daemons normally write debug.log in the data
  # directory. Keep the same retention policy and avoid interrupting the daemon.
  render_managed_file /etc/logrotate.d/multiflexcoin root root 0644 <<EOF
/var/lib/multiflexcoin/debug.log
/var/lib/multiflexcoin/testnet*/debug.log
/var/lib/multiflexcoin/regtest/debug.log {
    daily
    rotate ${retention_days}
    missingok
    notifempty
    compress
    delaycompress
    copytruncate
    su multiflex multiflex
    create 0640 multiflex multiflex
}
EOF

  # Journald can otherwise grow without a clear bound on small VPS systems.
  ensure_secure_root_directory /etc/systemd 0755
  ensure_secure_root_directory /etc/systemd/journald.conf.d 0755
  render_managed_file /etc/systemd/journald.conf.d/99-aalnase-pool-retention.conf root root 0644 <<EOF
[Journal]
SystemMaxUse=1G
RuntimeMaxUse=256M
MaxRetentionSec=${retention_days}day
Compress=yes
EOF
  systemctl restart systemd-journald

  # A conservative cleanup job for generated/transient files. It does not touch
  # blockchain data, wallets, PostgreSQL data, or current configs. Operator
  # backups made by this installer are kept for POOL_RETENTION_DAYS days.
  ensure_secure_root_directory /usr/local/sbin 0755
  render_managed_file /usr/local/sbin/aalnase-pool-maintenance.sh root root 0755 <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
RETENTION_DAYS="${POOL_RETENTION_DAYS:-30}"
DB_NAME="${MININGCORE_DB_NAME:-miningcore}"

# Remove old pool backups only from the product-owned namespace. Never cross
# into the administrator's generic backup directory.
POOL_BACKUP_ROOT=/root/backups/aalnase-pool
if [[ -e "$POOL_BACKUP_ROOT" || -L "$POOL_BACKUP_ROOT" ]]; then
  read -r backup_uid backup_mode < <(stat -c '%u %a' -- "$POOL_BACKUP_ROOT")
  if [[ -L "$POOL_BACKUP_ROOT" || ! -d "$POOL_BACKUP_ROOT" || "$backup_uid" != 0 ||
        ! "$backup_mode" =~ ^[0-7]{3,4}$ ]] || (( (8#$backup_mode & 8#022) != 0 )); then
    echo "Refusing unsafe pool backup cleanup root: $POOL_BACKUP_ROOT" >&2
    exit 1
  fi
  find "$POOL_BACKUP_ROOT" -xdev -mindepth 1 -maxdepth 1 -type d \
    -mtime +"${RETENTION_DAYS}" -exec rm -rf -- {} +
fi

# Compress any uncompressed rotated logs older than one day that logrotate left behind.
find /var/log/miningcore /var/lib/multiflexcoin -xdev -type f -name '*.log.[0-9]*' -mtime +1 ! -name '*.gz' -exec gzip -9 {} + 2>/dev/null || true

# Miningcore DB maintenance: non-blocking VACUUM ANALYZE. Autovacuum stays enabled,
# this timer is an extra predictable cleanup pass for shares/blocks/payments tables.
if systemctl is-active --quiet postgresql; then
  sudo -u postgres psql -d "${DB_NAME}" -v ON_ERROR_STOP=1 -c 'VACUUM (ANALYZE);' >/dev/null
fi
EOF

  render_managed_file /etc/systemd/system/aalnase-pool-maintenance.service root root 0644 <<EOF
[Unit]
Description=Aalnase Mining Pool daily cleanup and PostgreSQL vacuum
After=postgresql.service

[Service]
Type=oneshot
Environment=POOL_RETENTION_DAYS=${retention_days}
Environment=MININGCORE_DB_NAME=${postgres_db}
ExecStart=/usr/local/sbin/aalnase-pool-maintenance.sh
Nice=10
IOSchedulingClass=best-effort
IOSchedulingPriority=7
EOF

  render_managed_file /etc/systemd/system/aalnase-pool-maintenance.timer root root 0644 <<'EOF'
[Unit]
Description=Run Aalnase Mining Pool cleanup and PostgreSQL vacuum daily
ConditionPathExists=!/var/lib/aalnase-pool-installer/transaction

[Timer]
OnCalendar=*-*-* 03:20:00
RandomizedDelaySec=30m
Persistent=true

[Install]
WantedBy=timers.target
EOF

  systemctl daemon-reload

  # Validate logrotate syntax now so broken rotation config is caught during install.
  logrotate -d /etc/logrotate.d/miningcore >/dev/null
  logrotate -d /etc/logrotate.d/multiflexcoin >/dev/null
}

verify_release_attestation() {
  local candidate="$1" allowed_signers="$2"
  [[ ! -L "$allowed_signers" && -f "$allowed_signers" &&
     "$(stat -c '%u:%a:%h' -- "$allowed_signers")" == 0:600:1 ]] || {
    echo "Release signer trust root must be a root-owned mode-0600 regular file: $allowed_signers" >&2
    return 1
  }
  [[ ! -L "$candidate/MININGCORE-RELEASE-ATTESTATION" &&
     -f "$candidate/MININGCORE-RELEASE-ATTESTATION" &&
     ! -L "$candidate/MININGCORE-RELEASE-ATTESTATION.sig" &&
     -f "$candidate/MININGCORE-RELEASE-ATTESTATION.sig" ]] || {
    echo "Release attestation or detached signature is unsafe or missing" >&2
    return 1
  }
  ssh-keygen -Y verify -f "$allowed_signers" -I "$RELEASE_SIGNER_IDENTITY" \
    -n "$RELEASE_SIGNATURE_NAMESPACE" -s "$candidate/MININGCORE-RELEASE-ATTESTATION.sig" \
    < "$candidate/MININGCORE-RELEASE-ATTESTATION" >/dev/null
}

validate_reviewed_miningcore_candidate() {
  local candidate="$1"

  verify_release_attestation "$candidate" "$RELEASE_ALLOWED_SIGNERS"

  python3 - "$candidate" "$EXPECTED_UPGRADE_MANIFEST_SHA256" \
      "$EXPECTED_UPGRADE_SOURCE_SHA256" "$EXPECTED_UPGRADE_SOURCE_HEAD" \
      "$EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256" \
      "$EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256" <<'PY'
import hashlib, os, pathlib, stat, subprocess, sys

root = pathlib.Path(sys.argv[1])
expected_manifest, expected_source, expected_head, expected_source_inventory, expected_production_inventory = sys.argv[2:]
expected_native = sorted('''libbeamhash.so libblake3_dotnet.so libcortexcuckoocycle.so
libcryptonight.so libcryptonote.so libdero.so libetchash.so libethhash.so
libethhashb3.so libfiropow.so libkawpow.so libmeowpow.so libmeraki.so
libmultihash.so libnexapow.so libpanthera.so libphihash.so libprogpowz.so
librandomarq.so librandomx.so libsccpow.so libubqhash.so libverushash.so
libxelishashv3.so libzanonote.so'''.split())
if not root.is_absolute() or os.path.realpath(root) != str(root):
    raise SystemExit('candidate path must be absolute and canonical')
root_st = os.lstat(root)
if not stat.S_ISDIR(root_st.st_mode) or stat.S_ISLNK(root_st.st_mode):
    raise SystemExit('candidate root must be a real directory')
if root_st.st_uid != 0 or root_st.st_gid != 0 or stat.S_IMODE(root_st.st_mode) != 0o755:
    raise SystemExit('candidate root must be root-owned mode 0755')
entries = sorted(root.iterdir(), key=lambda p: os.fsencode(p.name))
for entry in entries:
    st = os.lstat(entry)
    if not stat.S_ISREG(st.st_mode) or st.st_nlink != 1 or st.st_uid != 0 or st.st_gid != 0:
        raise SystemExit(f'unsafe candidate entry: {entry.name}')
    expected_mode = 0o755 if entry.name == 'Miningcore' else 0o644
    if stat.S_IMODE(st.st_mode) != expected_mode:
        raise SystemExit(f'unsafe candidate mode: {entry.name}')
manifest = root / 'PAYLOAD-SHA256SUMS'
actual_manifest = hashlib.sha256(manifest.read_bytes()).hexdigest()
if actual_manifest != expected_manifest:
    raise SystemExit('candidate manifest digest mismatch')
listed = set()
for line in manifest.read_text(encoding='utf-8').splitlines():
    digest, relative = line.split('  ', 1)
    if not relative.startswith('./') or '/' in relative[2:]:
        raise SystemExit('unsafe manifest path')
    name = relative[2:]
    payload = root / name
    if hashlib.sha256(payload.read_bytes()).hexdigest() != digest:
        raise SystemExit(f'payload digest mismatch: {name}')
    listed.add(name)
expected_files = {p.name for p in entries} - {
    'PAYLOAD-SHA256SUMS', 'MININGCORE-RELEASE-ATTESTATION',
    'MININGCORE-RELEASE-ATTESTATION.sig'}
if listed != expected_files:
    raise SystemExit('manifest inventory mismatch')
attestation_lines = (root / 'MININGCORE-RELEASE-ATTESTATION').read_text(
    encoding='utf-8').splitlines()
if attestation_lines != [
        f'source_sha256={expected_source}', f'source_head={expected_head}',
        f'manifest_sha256={expected_manifest}',
        f'source_inventory_sha256={expected_source_inventory}',
        f'production_inventory_sha256={expected_production_inventory}']:
    raise SystemExit('release attestation does not bind the reviewed candidate')
provenance = dict(line.split('=', 1) for line in
    (root / 'MININGCORE-PROVENANCE').read_text(encoding='utf-8').splitlines() if '=' in line)
if provenance.get('source_sha256') != expected_source or provenance.get('source_head') != expected_head:
    raise SystemExit('candidate provenance mismatch')
native = sorted(p.name for p in entries if p.name.endswith('.so'))
if native != expected_native:
    raise SystemExit('candidate native library allowlist mismatch')
for name in native:
    description = subprocess.check_output(['file', '-b', str(root / name)], text=True)
    if 'ELF 64-bit' not in description or 'x86-64' not in description:
        raise SystemExit(f'candidate native architecture mismatch: {name}')
PY
}

validate_upgrade_settings() {
  local candidate="$1" config=/etc/miningcore/config.json actual_config_sha

  EXPECTED_UPGRADE_SOURCE_SHA256="${EXPECTED_UPGRADE_SOURCE_SHA256:?Set reviewed source SHA-256}"
  EXPECTED_UPGRADE_SOURCE_HEAD="${EXPECTED_UPGRADE_SOURCE_HEAD:?Set reviewed source HEAD}"
  EXPECTED_UPGRADE_MANIFEST_SHA256="${EXPECTED_UPGRADE_MANIFEST_SHA256:?Set reviewed manifest SHA-256}"
  EXPECTED_UPGRADE_CONFIG_SHA256="${EXPECTED_UPGRADE_CONFIG_SHA256:?Set current live config SHA-256}"
  EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256="${EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256:?Set reviewed source-inventory SHA-256}"
  EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256="${EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256:?Set reviewed production-inventory SHA-256}"
  UPGRADE_POOL_ID="${UPGRADE_POOL_ID:-mflex}"
  UPGRADE_HOLD_MINIMUM="${UPGRADE_HOLD_MINIMUM:-1000000000000}"
  UPGRADE_FB_ENABLED="${UPGRADE_FB_ENABLED:-false}"
  command -v ssh-keygen >/dev/null || { echo "ssh-keygen is required for release verification" >&2; return 1; }
  for value in "$EXPECTED_UPGRADE_SOURCE_SHA256" "$EXPECTED_UPGRADE_MANIFEST_SHA256" \
      "$EXPECTED_UPGRADE_CONFIG_SHA256" "$EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256" \
      "$EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256"; do
    [[ "$value" =~ ^[0-9a-f]{64}$ ]] || { echo "Upgrade digest is malformed" >&2; return 1; }
  done
  [[ "$EXPECTED_UPGRADE_SOURCE_HEAD" =~ ^[0-9a-f]{40}$ ]] || {
    echo "Upgrade source HEAD is malformed" >&2; return 1;
  }
  validate_config_atom UPGRADE_POOL_ID "$UPGRADE_POOL_ID" '^[A-Za-z0-9_-]+$' 1 64
  [[ "$UPGRADE_HOLD_MINIMUM" =~ ^[1-9][0-9]{6,17}$ ]] || {
    echo "UPGRADE_HOLD_MINIMUM must be a large positive decimal integer" >&2; return 1;
  }
  [[ "$UPGRADE_FB_ENABLED" == false || "$UPGRADE_FB_ENABLED" == true ]] || {
    echo "UPGRADE_FB_ENABLED must be true or false" >&2; return 1;
  }
  [[ ! -L "$config" && -f "$config" && "$(stat -c '%u:%a:%h' -- "$config")" == 0:640:1 ]] || {
    echo "Live Miningcore config is unsafe" >&2; return 1;
  }
  actual_config_sha="$(sha256sum -- "$config" | cut -d' ' -f1)"
  [[ "$actual_config_sha" == "$EXPECTED_UPGRADE_CONFIG_SHA256" ]] || {
    echo "Live Miningcore config changed since review" >&2; return 1;
  }
  validate_reviewed_miningcore_candidate "$candidate"
}

stage_reviewed_miningcore_candidate() {
  local candidate="$1" release_dir
  release_dir="/opt/miningcore-releases/.staging.$(random_secret)"
  set_transaction_state PENDING_MININGCORE_RELEASE pending-miningcore-release "$release_dir"
  install -d -o root -g root -m 0700 "$release_dir"
  cp -a --no-preserve=ownership -- "$candidate/." "$release_dir/"
  chown -R root:root "$release_dir"
  normalize_miningcore_release_permissions "$release_dir"
  validate_reviewed_miningcore_candidate "$release_dir"
}

render_upgrade_miningcore_config() {
  local config=/etc/miningcore/config.json candidate final_config
  [[ "$(sha256sum -- "$config" | cut -d' ' -f1)" == "$EXPECTED_UPGRADE_CONFIG_SHA256" ]] || {
    echo "Live Miningcore config changed before transactional rendering" >&2; return 1
  }
  final_config="$INSTALL_TRANSACTION_DIR/upgrade-final-config"
  [[ ! -e "$final_config" && ! -L "$final_config" ]] || {
    echo "Unsafe pre-existing final upgrade config" >&2; return 1
  }
  python3 -B "$REPO_ROOT/contrib/install/transform-miningcore-upgrade-config.py" \
    "$config" "$final_config" "$UPGRADE_POOL_ID" "$UPGRADE_HOLD_MINIMUM" "$UPGRADE_FB_ENABLED" "final"
  chown root:root "$final_config"
  chmod 0600 "$final_config"
  sync -f -- "$final_config"
  set_transaction_state UPGRADE_FINAL_CONFIG_SHA256 upgrade-final-config-sha256 \
    "$(sha256sum -- "$final_config" | cut -d' ' -f1)"

  candidate="$(mktemp -p /etc/miningcore .config.json.upgrade.XXXXXXXX)"
  chmod 0600 "$candidate"
  if ! {
    python3 -B "$REPO_ROOT/contrib/install/transform-miningcore-upgrade-config.py" \
      "$config" "$candidate" "$UPGRADE_POOL_ID" "$UPGRADE_HOLD_MINIMUM" "$UPGRADE_FB_ENABLED" "health" &&
    chown root:miningcore "$candidate" &&
    chmod 0640 "$candidate" &&
    publish_managed_file "$candidate" "$config"
  }; then
    rm -f -- "$candidate"
    return 1
  fi
  set_transaction_state UPGRADE_CONFIG_SHA256 upgrade-config-sha256 \
    "$(sha256sum -- "$config" | cut -d' ' -f1)"
}

publish_final_upgrade_config() {
  local config=/etc/miningcore/config.json final_config="$INSTALL_TRANSACTION_DIR/upgrade-final-config"
  local current_sha candidate
  [[ "$UPGRADE_FINAL_CONFIG_SHA256" =~ ^[0-9a-f]{64}$ ]] || {
    echo "Final upgrade config digest is malformed" >&2; return 1
  }
  [[ ! -L "$final_config" && -f "$final_config" &&
     "$(stat -c '%u:%a:%h' -- "$final_config")" == 0:600:1 ]] || {
    echo "Final upgrade config artifact is unsafe" >&2; return 1
  }
  [[ "$(sha256sum -- "$final_config" | cut -d' ' -f1)" == "$UPGRADE_FINAL_CONFIG_SHA256" ]] || {
    echo "Final upgrade config artifact changed" >&2; return 1
  }
  current_sha="$(sha256sum -- "$config" | cut -d' ' -f1)"
  if [[ "$current_sha" == "$UPGRADE_CONFIG_SHA256" ]]; then
    candidate="$(mktemp -p /etc/miningcore .config.json.final.XXXXXXXX)"
    if ! { cp --no-preserve=ownership,mode -- "$final_config" "$candidate" &&
           chown root:miningcore "$candidate" && chmod 0640 "$candidate" &&
           publish_managed_file "$candidate" "$config"; }; then
      rm -f -- "$candidate"
      return 1
    fi
  elif [[ "$current_sha" != "$UPGRADE_FINAL_CONFIG_SHA256" ]]; then
    echo "Live config matches neither reviewed health nor final state" >&2
    return 1
  fi
  [[ "$(sha256sum -- "$config" | cut -d' ' -f1)" == "$UPGRADE_FINAL_CONFIG_SHA256" ]]
  python3 - "$config" "$UPGRADE_POOL_ID" "$UPGRADE_HOLD_MINIMUM" "$UPGRADE_FB_ENABLED" <<'PY'
import json, sys
with open(sys.argv[1], encoding='utf-8') as f:
    config=json.load(f)
target=next((p for p in config['pools'] if p.get('id') == sys.argv[2]), None)
if target is None or int(target['paymentProcessing']['minimumPayment']) != int(sys.argv[3]):
    raise SystemExit('MFLEX payout hold is missing from final config')
if target['auxPow']['fbFirstPayouts']['enabled'] is not (sys.argv[4] == 'true'):
    raise SystemExit('FB payout activation state changed in final config')
for pool in config['pools']:
    payment=pool.get('paymentProcessing') or {}
    if pool.get('enabled') is True and payment.get('enabled') is True and \
            payment.get('payoutOutboxEnabled') is not True:
        raise SystemExit(f"active payout lacks durable outbox: {pool.get('id')}")
PY
}

activate_committed_upgrade_config() {
  local bootstrap token_values cookie_name cookie_token request_token response status=0
  local -a tokens=()
  [[ "$UPGRADE_FINAL_CONFIG_SHA256" =~ ^[0-9a-f]{64}$ ]] || {
    echo "Final upgrade config digest is malformed before runtime activation" >&2
    return 1
  }
  if ! bootstrap="$(curl --fail --silent --show-error --max-time 5 \
      http://127.0.0.1:4000/api/admin/antiforgery/token)"; then
    echo "Could not obtain Miningcore runtime-activation antiforgery token" >&2
    status=1
  elif ! token_values="$(python3 -c '
import json,re,sys
data=json.load(sys.stdin)
def field(name):
    return data.get(name, data.get(name[0].upper() + name[1:])) if isinstance(data,dict) else None
name, cookie, request=(field("cookieName"), field("cookieToken"), field("requestToken"))
if not isinstance(name,str) or re.fullmatch(r"[A-Za-z0-9._-]{1,128}", name) is None:
    raise SystemExit(1)
if any(not isinstance(value,str) or re.fullmatch(r"[A-Za-z0-9_-]{20,4096}", value) is None
       for value in (cookie,request)):
    raise SystemExit(1)
print(name, cookie, request, sep="\n")
' <<<"$bootstrap")"; then
    echo "Miningcore returned malformed runtime-activation antiforgery tokens" >&2
    status=1
  else
    mapfile -t tokens <<<"$token_values"
    if [[ "${#tokens[@]}" != 3 ]]; then
      echo "Miningcore returned an incomplete runtime-activation antiforgery token set" >&2
      status=1
    else
      cookie_name="${tokens[0]}"
      cookie_token="${tokens[1]}"
      request_token="${tokens[2]}"
      if ! response="$(curl --fail --silent --show-error --max-time 15 \
          -H "Cookie: $cookie_name=$cookie_token" \
          -H "RequestVerificationToken: $request_token" -H 'Content-Type: application/json' \
          --data-binary "{\"configSha256\":\"$UPGRADE_FINAL_CONFIG_SHA256\"}" \
          http://127.0.0.1:4000/api/admin/upgrade/activate-committed-config)"; then
        echo "Miningcore rejected committed runtime payout activation" >&2
        status=1
      fi
    fi
  fi
  if [[ "$status" == 0 ]] && ! python3 - /etc/miningcore/config.json "$UPGRADE_FINAL_CONFIG_SHA256" "$response" <<'PY'
import json, sys
with open(sys.argv[1], encoding='utf-8') as handle:
    config=json.load(handle)
response=json.loads(sys.argv[3])
def field(name):
    return response.get(name, response.get(name[0].upper() + name[1:]))
if field('configSha256') != sys.argv[2]:
    raise SystemExit('Runtime activation acknowledged the wrong configuration digest')
enabled=[pool for pool in config['pools'] if pool.get('enabled') is True]
expected_payment=sorted(pool['id'] for pool in enabled
                        if (pool.get('paymentProcessing') or {}).get('enabled') is True)
expected_fb=sorted(pool['id'] for pool in enabled
                   if (((pool.get('auxPow') or {}).get('fbFirstPayouts') or {}).get('enabled')) is True)
if sorted(field('paymentProcessingEnabledPoolIds') or []) != expected_payment:
    raise SystemExit('Runtime activation acknowledged the wrong payment pool set')
if sorted(field('fbEnabledPoolIds') or []) != expected_fb:
    raise SystemExit('Runtime activation acknowledged the wrong FB pool set')
PY
  then
    status=1
  fi
  return "$status"
}

upgrade_postgres_schema() {
  local -a database
  mapfile -d '' -t database < <(python3 - /etc/miningcore/config.json <<'PY'
import json, sys
with open(sys.argv[1], encoding='utf-8') as f:
    postgres = json.load(f)['persistence']['postgres']
for key in ('database', 'user', 'password'):
    value = postgres.get(key)
    if not isinstance(value, str) or not value:
        raise SystemExit(f'missing PostgreSQL {key}')
    sys.stdout.write(value + '\0')
PY
  )
  if [[ "${#database[@]}" != 3 ]]; then
    unset database
    echo "Could not load PostgreSQL identity" >&2
    return 1
  fi
  MININGCORE_DB_NAME="${database[0]}"
  MININGCORE_DB_USER="${database[1]}"
  MININGCORE_DB_PASSWORD="${database[2]}"
  export MININGCORE_DB_NAME MININGCORE_DB_USER MININGCORE_DB_PASSWORD
  if ! setup_postgres_schema; then
    unset MININGCORE_DB_NAME MININGCORE_DB_USER MININGCORE_DB_PASSWORD database
    return 1
  fi
  if ! apply_pending_postgres_migrations; then
    unset MININGCORE_DB_NAME MININGCORE_DB_USER MININGCORE_DB_PASSWORD database
    return 1
  fi
  unset MININGCORE_DB_NAME MININGCORE_DB_USER MININGCORE_DB_PASSWORD database
}

install_upgrade_transaction_inhibitor() {
  ensure_secure_root_directory /etc/systemd/system/miningcore.service.d 0755
  render_managed_file /etc/systemd/system/miningcore.service.d/00-installer-transaction.conf \
    root root 0644 <<'EOF'
[Unit]
ConditionPathExists=!/var/lib/aalnase-pool-installer/transaction
ConditionPathExists=!/var/lib/aalnase-pool-installer/start-pending
EOF
  systemctl daemon-reload
}

stop_miningcore_for_upgrade() {
  systemctl stop miningcore
  systemctl is-active --quiet miningcore && return 1
  return 0
}

start_multiflex_after_commit() {
  systemctl daemon-reload
  systemctl enable multiflexd
  systemctl restart multiflexd
}

wait_for_multiflex_rpc() {
  local cli="/opt/multiflexcoin/bin/multiflex-cli"
  local conf="/etc/multiflexcoin/multiflex.conf"
  local datadir="/var/lib/multiflexcoin"
  local timeout="${MFLEX_RPC_WAIT_SECONDS:-300}"
  local i

  echo "Waiting for Multiflex RPC to become available (timeout ${timeout}s) ..."
  for ((i=0; i<timeout; i+=2)); do
    if "$cli" -conf="$conf" -datadir="$datadir" getblockchaininfo >/dev/null 2>&1; then
      return 0
    fi
    sleep 2
  done

  echo "Multiflex RPC did not become available within ${timeout}s" >&2
  systemctl status multiflexd --no-pager || true
  journalctl -u multiflexd -n 80 --no-pager || true
  exit 1
}

wait_for_multiflex_sync_hint() {
  local cli="/opt/multiflexcoin/bin/multiflex-cli"
  local conf="/etc/multiflexcoin/multiflex.conf"
  local datadir="/var/lib/multiflexcoin"
  local timeout="${MFLEX_SYNC_WAIT_SECONDS:-600}"
  local info blocks headers ibd size i

  echo "Checking Multiflex chain size and sync state ..."
  du -sh "$datadir" 2>/dev/null || true

  for ((i=0; i<timeout; i+=5)); do
    info="$($cli -conf="$conf" -datadir="$datadir" getblockchaininfo 2>/dev/null || true)"
    if [[ -n "$info" ]]; then
      blocks="$(python3 -c 'import json,sys; d=json.load(sys.stdin); print(d.get("blocks", 0))' <<<"$info")"
      headers="$(python3 -c 'import json,sys; d=json.load(sys.stdin); print(d.get("headers", 0))' <<<"$info")"
      ibd="$(python3 -c 'import json,sys; d=json.load(sys.stdin); print(str(d.get("initialblockdownload", True)).lower())' <<<"$info")"
      size="$(du -sh "$datadir" 2>/dev/null | awk '{print $1}')"
      echo "MFLEX sync: blocks=${blocks}, headers=${headers}, initialblockdownload=${ibd}, datadir=${size:-unknown}"

      # Do not block forever on a brand-new/small chain where DNS peers may take
      # a while. Miningcore can start once RPC is online; it will reconnect as the
      # daemon syncs. If IBD is already false, great.
      if [[ "$ibd" == "false" ]]; then
        return 0
      fi
    fi
    sleep 5
  done

  echo "MFLEX is still in initial block download after ${timeout}s; continuing anyway because the chain is small and Miningcore can be restarted later if needed."
}

ensure_mflex_pool_address() {
  local cli="/opt/multiflexcoin/bin/multiflex-cli"
  local conf="/etc/multiflexcoin/multiflex.conf"
  local datadir="/var/lib/multiflexcoin"
  local wallet="${MFLEX_POOL_WALLET_NAME:-poolwallet}"

  if ! "$cli" -conf="$conf" -datadir="$datadir" listwallets |
      jq -e --arg wallet "$wallet" 'index($wallet) != null' >/dev/null; then
    echo "MFLEX wallet '$wallet' must already exist and be loaded; the installer will not create or mutate wallets" >&2
    exit 1
  fi
  if ! "$cli" -conf="$conf" -datadir="$datadir" validateaddress "$MFLEX_POOL_ADDRESS" |
      jq -e '.isvalid == true' >/dev/null; then
    echo "MFLEX_POOL_ADDRESS is not valid for the installed daemon" >&2
    exit 1
  fi
  if ! "$cli" -conf="$conf" -datadir="$datadir" -rpcwallet="$wallet" \
      getaddressinfo "$MFLEX_POOL_ADDRESS" | jq -e '.ismine == true' >/dev/null; then
    echo "MFLEX_POOL_ADDRESS must belong to the pre-provisioned pool wallet '$wallet'" >&2
    exit 1
  fi

  export MFLEX_POOL_ADDRESS
  echo "Validated the provided MFLEX pool address against wallet '$wallet'"
}

start_miningcore_after_commit() {
  local attempt active_release="${1:-}"

  systemctl daemon-reload
  systemctl enable miningcore
  if [[ -z "$active_release" ]]; then
    active_release="$(readlink -f /opt/miningcore)"
  fi
  [[ -n "$active_release" && "$active_release" == /* && -d "$active_release" && ! -L "$active_release" ]] || {
    echo "Committed Miningcore release path is unavailable or unsafe" >&2
    return 1
  }
  if miningcore_release_is_active "$active_release"; then
    echo "Miningcore already runs the committed release; not restarting it again"
  else
    if systemctl is-active --quiet miningcore; then
      echo "Miningcore is active with an executable outside the committed release" >&2
      return 1
    fi
    if ! systemctl restart miningcore; then
      journalctl -u miningcore -n 50 --no-pager >&2 || true
      return 1
    fi
  fi
  if ! systemctl is-active --quiet miningcore; then
    systemctl status miningcore --no-pager >&2 || true
    journalctl -u miningcore -n 50 --no-pager >&2 || true
    return 1
  fi
  for attempt in {1..30}; do
    if curl --fail --silent --show-error --max-time 2 http://127.0.0.1:4000/api/pools >/dev/null; then
      break
    fi
    if (( attempt == 30 )); then
      journalctl -u miningcore -n 50 --no-pager >&2 || true
      echo "Miningcore API health check did not become ready" >&2
      return 1
    fi
    sleep 2
  done
  systemctl status miningcore --no-pager
}

miningcore_release_is_active() {
  local expected_release="$1" main_pid executable
  systemctl is-active --quiet miningcore || return 1
  main_pid="$(systemctl show --property MainPID --value miningcore)"
  [[ "$main_pid" =~ ^[1-9][0-9]*$ ]] || return 1
  executable="$(readlink -f "/proc/$main_pid/exe")"
  [[ "$executable" == "$expected_release/Miningcore" ]]
}

start_maintenance_after_commit() {
  systemctl enable --now aalnase-pool-maintenance.timer
}

fail_committed_upgrade_health() {
  local status="${1:-1}" failed=false phase

  trap - ERR INT TERM
  [[ "$status" =~ ^[0-9]+$ && "$status" != 0 ]] || status=1
  if [[ -e "$INSTALL_START_PENDING" || -L "$INSTALL_START_PENDING" ]]; then
    if [[ -L "$INSTALL_START_PENDING" || ! -f "$INSTALL_START_PENDING" ||
          "$(stat -c '%u:%a:%h' -- "$INSTALL_START_PENDING")" != 0:600:1 ]]; then
      echo "Unsafe committed-start inhibitor after upgrade health failure" >&2
      failed=true
    fi
  else
    publish_install_start_pending || failed=true
  fi
  systemctl daemon-reload || failed=true
  systemctl stop miningcore || failed=true
  if systemctl is-active --quiet miningcore; then
    echo "Miningcore remained active after committed upgrade health failure" >&2
    failed=true
  fi
  phase="$(read_transaction_state phase missing)"
  case "$phase" in
    final-config-pending|final-config-published|final-services-starting) ;;
    *) record_transaction_state phase committed-start-pending || failed=true ;;
  esac
  if [[ "$failed" == true ]]; then
    echo "Committed upgrade failed and could not be fully re-inhibited; manual recovery is required" >&2
  else
    echo "Committed upgrade health failed; Miningcore is stopped and startup is inhibited; run --recover after diagnosis" >&2
  fi
  exit "$status"
}

capture_balance_snapshot_sha256() {
  local db_name="$1"
  sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d "$db_name" -Atqc \
    "COPY (SELECT poolid, address, amount::text, created::text, updated::text FROM balances ORDER BY poolid, address) TO STDOUT WITH (FORMAT csv, FORCE_QUOTE *)" |
    sha256sum | cut -d' ' -f1
}

wait_for_completed_payout_cycle() {
  local db_name="$1" baseline="$2" expected_pool_ids="$3" deadline state
  [[ "$baseline" =~ ^[0-9]+$ ]] || {
    echo "Payout worker cycle baseline is malformed" >&2
    return 1
  }
  deadline=$(( $(date +%s) + UPGRADE_HEALTH_PAYOUT_CYCLE_TIMEOUT_SECONDS ))
  while (( $(date +%s) < deadline )); do
    state="$(sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d "$db_name" -Atqc \
      "SELECT cycleid::text || '|' || (completed IS NOT NULL)::text || '|' ||
              COALESCE(array_to_string(observedpoolids, ','), '')
       FROM payout_worker_cycles
       WHERE singleton = 1 AND cycleid > $baseline")"
    if [[ "$state" =~ ^[0-9]+\|true\|(.*)$ ]]; then
      if [[ "${BASH_REMATCH[1]}" == "$expected_pool_ids" ]]; then
        return 0
      fi
      echo "Completed payout worker cycle did not observe the exact enabled pool set" >&2
      return 1
    fi
    [[ -z "$state" || "$state" =~ ^[0-9]+\|false\|$ ]] || {
      echo "Payout worker cycle state is malformed" >&2
      return 1
    }
    sleep 1
  done
  echo "No complete payout worker cycle was durably acknowledged during upgrade health" >&2
  return 1
}

ensure_install_start_pending() {
  if [[ -e "$INSTALL_START_PENDING" || -L "$INSTALL_START_PENDING" ]]; then
    [[ ! -L "$INSTALL_START_PENDING" && -f "$INSTALL_START_PENDING" &&
       "$(stat -c '%u:%a:%h' -- "$INSTALL_START_PENDING")" == 0:600:1 ]] || {
      echo "Committed-start inhibitor is unsafe" >&2
      return 1
    }
  else
    publish_install_start_pending
  fi
}

finalize_committed_upgrade() {
  local active_release="$1" expected_ids="$2"
  trap 'fail_committed_upgrade_health $?' ERR INT TERM
  record_transaction_state phase final-config-pending
  ensure_install_start_pending
  publish_final_upgrade_config
  record_transaction_state phase final-config-published
  record_transaction_state phase final-services-starting
  remove_install_start_pending
  start_miningcore_after_commit "$active_release"
  activate_committed_upgrade_config
  curl -fsS http://127.0.0.1:4000/api/pools | python3 -c '
import json,sys
expected=set(sys.argv[1].split(","))
payload=json.load(sys.stdin)
actual={p["id"] for p in payload.get("pools",[])}
raise SystemExit(0 if actual == expected else 1)
' "$expected_ids"
  record_transaction_state phase services-started
  discard_install_journal "$INSTALL_COMMITTED_DIR" committed
  trap - ERR INT TERM
}

complete_committed_upgrade() {
  local active_release db_name open_outboxes changed_outboxes new_payments new_balance_changes \
    balance_snapshot expected_ids phase payout_cycle_baseline
  # Recovery may enter here after the start inhibitor was already removed and
  # Miningcore is running. Arm fail-closed handling before the first validation.
  trap 'fail_committed_upgrade_health $?' ERR INT TERM
  [[ "$INSTALL_TRANSACTION_DIR" == "$INSTALL_COMMITTED_DIR" &&
     -d "$INSTALL_COMMITTED_DIR" && ! -L "$INSTALL_COMMITTED_DIR" ]] || {
    echo "Committed upgrade journal is unavailable" >&2
    return 1
  }
  [[ "$TRANSACTION_MODE" == upgrade ]] || { echo "Committed transaction is not an upgrade" >&2; return 1; }
  EXPECTED_UPGRADE_SOURCE_SHA256="$UPGRADE_SOURCE_SHA256"
  EXPECTED_UPGRADE_SOURCE_HEAD="$UPGRADE_SOURCE_HEAD"
  EXPECTED_UPGRADE_MANIFEST_SHA256="$UPGRADE_MANIFEST_SHA256"
  active_release="$(readlink -f /opt/miningcore)"
  [[ "$active_release" == "$PENDING_MININGCORE_RELEASE" ]] || {
    echo "Committed Miningcore pointer does not target the reviewed release" >&2; return 1;
  }
  validate_reviewed_miningcore_candidate "$active_release"
  phase="$(read_transaction_state phase missing)"
  case "$phase" in
    final-config-pending|final-config-published|final-services-starting)
      expected_ids="$UPGRADE_EXPECTED_POOL_IDS"
      finalize_committed_upgrade "$active_release" "$expected_ids"
      return 0
      ;;
  esac
  [[ "$(sha256sum -- /etc/miningcore/config.json | cut -d' ' -f1)" == "$UPGRADE_CONFIG_SHA256" ]] || {
    echo "Committed upgrade config changed" >&2; return 1;
  }
  python3 - /etc/miningcore/config.json "$UPGRADE_POOL_ID" "$UPGRADE_HOLD_MINIMUM" <<'PY'
import json, sys
with open(sys.argv[1], encoding='utf-8') as f:
    config=json.load(f)
target=next((p for p in config['pools'] if p.get('id') == sys.argv[2]), None)
if target is None or int(target['paymentProcessing']['minimumPayment']) != int(sys.argv[3]):
    raise SystemExit('MFLEX payout hold is missing')
if float(target['auxPow']['fbFirstPayouts']['minimumPayout']) != 1.0:
    raise SystemExit('FB payout minimum changed')
if target['auxPow']['fbFirstPayouts']['enabled'] is not False:
    raise SystemExit('FB payout activated during committed health validation')
for pool in config['pools']:
    if pool.get('enabled') is True and \
            (pool.get('paymentProcessing') or {}).get('enabled') is not False:
        raise SystemExit(f"payout is not globally held: {pool.get('id')}")
PY
  db_name="$(python3 -c 'import json; print(json.load(open("/etc/miningcore/config.json"))["persistence"]["postgres"]["database"])')"
  [[ "$(sudo -u postgres psql -d "$db_name" -Atqc "SELECT (to_regclass('public.auxpow_candidates') IS NOT NULL AND to_regclass('public.payout_outbox') IS NOT NULL AND to_regclass('public.payout_outbox_reconciliation_audit') IS NOT NULL AND to_regclass('public.payout_worker_cycles') IS NOT NULL AND (SELECT count(*) = 3 FROM pg_attribute WHERE attrelid = 'public.payout_outbox'::regclass AND attname IN ('networkid','daemonid','walletid') AND attnotnull AND NOT attisdropped))::int")" == 1 ]] || {
    echo "Committed payout safety schema is incomplete" >&2; return 1;
  }

  if [[ "$phase" != services-starting ]]; then
    record_transaction_state phase release-validated
  fi
  if [[ -z "$UPGRADE_STARTED_EPOCH" ]]; then
    set_transaction_state UPGRADE_STARTED_EPOCH upgrade-started-epoch "$(date +%s)"
  fi
  open_outboxes="$(sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d "$db_name" -Atqc \
    "SELECT count(*) FROM payout_outbox WHERE status IN ('prepared','broadcasting','broadcast','unknown','failed')")"
  [[ "$open_outboxes" == 0 ]] || {
    echo "Upgrade health start requires a globally empty open payout outbox" >&2; return 1;
  }
  if [[ -z "$UPGRADE_PAYOUT_CYCLE_BASELINE" ]]; then
    payout_cycle_baseline="$(sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d "$db_name" -Atqc \
      "SELECT cycleid FROM payout_worker_cycles WHERE singleton = 1")"
    [[ "$payout_cycle_baseline" =~ ^[0-9]+$ ]] || {
      echo "Could not capture payout worker cycle baseline" >&2; return 1;
    }
    set_transaction_state UPGRADE_PAYOUT_CYCLE_BASELINE upgrade-payout-cycle-baseline \
      "$payout_cycle_baseline"
  fi
  if [[ -z "$UPGRADE_BALANCE_SNAPSHOT_SHA256" ]]; then
    if [[ "${JOURNAL_FORMAT_VERSION:-2}" == 1 &&
          "$(read_transaction_state phase missing)" == release-validated ]]; then
      echo "Legacy upgrade journal has no pre-start balance snapshot; refusing automatic recovery" >&2
      return 1
    fi
    set_transaction_state UPGRADE_BALANCE_SNAPSHOT_SHA256 upgrade-balance-snapshot-sha256 \
      "$(capture_balance_snapshot_sha256 "$db_name")"
  fi
  [[ "$UPGRADE_BALANCE_SNAPSHOT_SHA256" =~ ^[0-9a-f]{64}$ ]] || {
    echo "Upgrade balance snapshot is malformed" >&2; return 1;
  }
  if [[ "$phase" != services-starting ]]; then
    record_transaction_state phase services-starting
  fi
  remove_install_start_pending
  start_miningcore_after_commit "$active_release"
  expected_ids="$UPGRADE_EXPECTED_POOL_IDS"
  curl -fsS http://127.0.0.1:4000/api/pools | python3 -c '
import json,sys
expected=set(sys.argv[1].split(","))
payload=json.load(sys.stdin)
actual={p["id"] for p in payload.get("pools",[])}
raise SystemExit(0 if actual == expected else 1)
' "$expected_ids"
  wait_for_completed_payout_cycle "$db_name" "$UPGRADE_PAYOUT_CYCLE_BASELINE" "$expected_ids"
  changed_outboxes="$(sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d "$db_name" -Atqc \
    "SELECT count(*) FROM payout_outbox WHERE updated >= to_timestamp($UPGRADE_STARTED_EPOCH)")"
  new_payments="$(sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d "$db_name" -Atqc \
    "SELECT count(*) FROM payments WHERE created >= to_timestamp($UPGRADE_STARTED_EPOCH)")"
  new_balance_changes="$(sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d "$db_name" -Atqc \
    "SELECT count(*) FROM balance_changes WHERE created >= to_timestamp($UPGRADE_STARTED_EPOCH)")"
  balance_snapshot="$(capture_balance_snapshot_sha256 "$db_name")"
  [[ "$changed_outboxes" == 0 && "$new_payments" == 0 && "$new_balance_changes" == 0 &&
     "$balance_snapshot" == "$UPGRADE_BALANCE_SNAPSHOT_SHA256" ]] || {
    echo "Upgrade health window contained an unexpected global financial side effect" >&2; return 1;
  }
  finalize_committed_upgrade "$active_release" "$expected_ids"
}

preflight_and_upgrade_reviewed_release_bundle() (
  set -euo pipefail
  local bundle="$1" stage source_archive candidate_archive source_inventory production_inventory
  local release_envelope release_envelope_signature extract_root candidate database_name
  local -a roots

  [[ "$bundle" == /* && ! -L "$bundle" && -d "$bundle" && "$(readlink -f -- "$bundle")" == "$bundle" ]] || {
    echo "Reviewed release bundle must be an absolute canonical real directory" >&2
    return 1
  }
  EXPECTED_UPGRADE_SOURCE_SHA256="${EXPECTED_UPGRADE_SOURCE_SHA256:?Set reviewed source SHA-256}"
  EXPECTED_UPGRADE_SOURCE_HEAD="${EXPECTED_UPGRADE_SOURCE_HEAD:?Set reviewed source HEAD}"
  EXPECTED_UPGRADE_MANIFEST_SHA256="${EXPECTED_UPGRADE_MANIFEST_SHA256:?Set reviewed manifest SHA-256}"
  EXPECTED_UPGRADE_CONFIG_SHA256="${EXPECTED_UPGRADE_CONFIG_SHA256:?Set current live config SHA-256}"
  EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256="${EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256:?Set reviewed source-archive SHA-256}"
  EXPECTED_UPGRADE_CANDIDATE_SHA256="${EXPECTED_UPGRADE_CANDIDATE_SHA256:?Set reviewed candidate-archive SHA-256}"
  EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256="${EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256:?Set reviewed source-inventory SHA-256}"
  EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256="${EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256:?Set reviewed production-inventory SHA-256}"
  for value in "$EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256" "$EXPECTED_UPGRADE_CANDIDATE_SHA256" "$EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256" \
      "$EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256"; do
    [[ "$value" =~ ^[0-9a-f]{64}$ ]] || { echo "Reviewed bundle digest is malformed" >&2; return 1; }
  done

  stage="$(mktemp -d /var/tmp/mflex-reviewed-release.XXXXXXXX)"
  chmod 0700 "$stage"
  trap 'rm -rf -- "$stage"' EXIT
  for name in miningcore-source.tar.gz miningcore-candidate.tar.gz source-inventory.nul \
      production-inventory.json release-envelope release-envelope.sig; do
    [[ ! -L "$bundle/$name" && -f "$bundle/$name" && "$(stat -c '%h' -- "$bundle/$name")" == 1 ]] || {
      echo "Unsafe or missing reviewed bundle member: $name" >&2
      return 1
    }
    cp --reflink=never --no-dereference -- "$bundle/$name" "$stage/$name"
    chown root:root "$stage/$name"
    chmod 0400 "$stage/$name"
  done
  source_archive="$stage/miningcore-source.tar.gz"
  candidate_archive="$stage/miningcore-candidate.tar.gz"
  source_inventory="$stage/source-inventory.nul"
  production_inventory="$stage/production-inventory.json"
  release_envelope="$stage/release-envelope"
  release_envelope_signature="$stage/release-envelope.sig"

  [[ "$(sha256sum -- "$source_archive" | cut -d' ' -f1)" == "$EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256" ]] || {
    echo "Reviewed source archive digest mismatch" >&2; return 1
  }
  [[ "$(sha256sum -- "$candidate_archive" | cut -d' ' -f1)" == "$EXPECTED_UPGRADE_CANDIDATE_SHA256" ]] || {
    echo "Reviewed candidate archive digest mismatch" >&2; return 1
  }
  [[ "$(sha256sum -- "$source_inventory" | cut -d' ' -f1)" == "$EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256" ]] || {
    echo "Reviewed source inventory digest mismatch" >&2; return 1
  }
  [[ "$(sha256sum -- "$production_inventory" | cut -d' ' -f1)" == "$EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256" ]] || {
    echo "Reviewed production inventory digest mismatch" >&2; return 1
  }

  python3 -B "$REPO_ROOT/contrib/install/prevalidate-release-archives.py" \
    "$source_archive" "$candidate_archive" "$source_inventory" "$RELEASE_ALLOWED_SIGNERS" \
    "$release_envelope" "$release_envelope_signature" \
    "$EXPECTED_UPGRADE_SOURCE_SHA256" "$EXPECTED_UPGRADE_SOURCE_HEAD" \
    "$EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256" \
    "$EXPECTED_UPGRADE_CANDIDATE_SHA256" "$EXPECTED_UPGRADE_MANIFEST_SHA256" \
    "$EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256" "$EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256"
  python3 -B "$REPO_ROOT/contrib/install/validate-production-inventory.py" \
    "$production_inventory" /etc/miningcore/config.json "$EXPECTED_UPGRADE_SOURCE_SHA256" \
    "$EXPECTED_UPGRADE_SOURCE_HEAD" "$EXPECTED_UPGRADE_CONFIG_SHA256"

  database_name="$(python3 - /etc/miningcore/config.json <<'PY'
import json, re, sys
with open(sys.argv[1], encoding='utf-8') as stream:
    value = json.load(stream)['persistence']['postgres']['database']
if not isinstance(value, str) or re.fullmatch(r'[A-Za-z_][A-Za-z0-9_-]{0,62}', value) is None:
    raise SystemExit('unsafe PostgreSQL database name')
print(value)
PY
  )"
  preflight_payout_outbox_identity_migration "$database_name"

  extract_root="$stage/extracted"
  install -d -o root -g root -m 0700 "$extract_root"
  tar --extract --gzip --no-same-owner --no-same-permissions --file "$candidate_archive" --directory "$extract_root"
  shopt -s nullglob dotglob
  roots=("$extract_root"/*)
  shopt -u nullglob dotglob
  [[ "${#roots[@]}" == 1 && -d "${roots[0]}" && ! -L "${roots[0]}" ]] || {
    echo "Reviewed candidate extraction has an invalid root" >&2
    return 1
  }
  candidate="${roots[0]}"
  chown -R root:root "$candidate"
  normalize_miningcore_release_permissions "$candidate"
  validate_reviewed_miningcore_candidate "$candidate"
  upgrade_miningcore_release "$candidate"
)

upgrade_miningcore_release() {
  local candidate="$1" expected_pool_ids requested_upgrade_hold_minimum requested_upgrade_fb_enabled
  validate_upgrade_settings "$candidate"
  # Journal initialization resets the UPGRADE_* globals. Preserve the already
  # validated operator settings before begin_install_transaction so empty or
  # default journal values cannot replace the financial safety policy.
  requested_upgrade_hold_minimum="$UPGRADE_HOLD_MINIMUM"
  requested_upgrade_fb_enabled="$UPGRADE_FB_ENABLED"
  expected_pool_ids="$(python3 -c 'import json; c=json.load(open("/etc/miningcore/config.json")); print(",".join(sorted(p["id"] for p in c["pools"] if p.get("enabled") is True)))')"
  [[ -n "$expected_pool_ids" ]] || { echo "No enabled production pools" >&2; return 1; }
  begin_install_transaction
  # The exact prior metadata is now journaled. Harden legacy service-owned
  # parents before any atomic managed-file publication; rollback restores the
  # captured metadata after restoring the files.
  ensure_service_directory /etc/miningcore root miningcore 0750
  set_transaction_state TRANSACTION_MODE transaction-mode upgrade
  set_transaction_state UPGRADE_SOURCE_SHA256 upgrade-source-sha256 "$EXPECTED_UPGRADE_SOURCE_SHA256"
  set_transaction_state UPGRADE_SOURCE_HEAD upgrade-source-head "$EXPECTED_UPGRADE_SOURCE_HEAD"
  set_transaction_state UPGRADE_MANIFEST_SHA256 upgrade-manifest-sha256 "$EXPECTED_UPGRADE_MANIFEST_SHA256"
  set_transaction_state UPGRADE_POOL_ID upgrade-pool-id "$UPGRADE_POOL_ID"
  set_transaction_state UPGRADE_HOLD_MINIMUM upgrade-hold-minimum "$requested_upgrade_hold_minimum"
  set_transaction_state UPGRADE_FB_ENABLED upgrade-fb-enabled "$requested_upgrade_fb_enabled"
  set_transaction_state UPGRADE_EXPECTED_POOL_IDS upgrade-expected-pool-ids "$expected_pool_ids"
  install_upgrade_transaction_inhibitor
  stage_reviewed_miningcore_candidate "$candidate"
  render_upgrade_miningcore_config
  stop_miningcore_for_upgrade
  upgrade_postgres_schema
  activate_pending_releases
  commit_install_transaction
  complete_committed_upgrade
}

complete_committed_install() {
  [[ "$INSTALL_TRANSACTION_DIR" == "$INSTALL_COMMITTED_DIR" &&
     -d "$INSTALL_COMMITTED_DIR" && ! -L "$INSTALL_COMMITTED_DIR" ]] || {
    echo "Committed installation journal is unavailable" >&2
    return 1
  }
  validate_config_atom MFLEX_POOL_ADDRESS "$MFLEX_POOL_ADDRESS" '^[A-Za-z0-9]+$' 20 128
  validate_config_atom MFLEX_POOL_WALLET_NAME "$MFLEX_POOL_WALLET_NAME" '^[A-Za-z0-9_.-]+$' 1 64

  start_multiflex_after_commit
  wait_for_multiflex_rpc
  wait_for_multiflex_sync_hint
  ensure_mflex_pool_address

  # The phase record is durable before removing the reboot inhibitor. A crash
  # after this point may auto-start Miningcore, but only after wallet ownership
  # and daemon RPC readiness were successfully validated.
  record_transaction_state phase wallet-validated
  remove_install_start_pending
  start_miningcore_after_commit
  start_maintenance_after_commit
  record_transaction_state phase services-started
  discard_install_journal "$INSTALL_COMMITTED_DIR" committed
}

resume_committed_install() {
  local phase
  phase="$(read_transaction_state phase missing)"
  case "$phase" in
    committing|committed-start-pending)
      if [[ -L "$INSTALL_START_PENDING" || ! -f "$INSTALL_START_PENDING" ]]; then
        echo "Committed startup is pending but its service inhibitor is missing" >&2
        return 1
      fi
      ;;
    wallet-validated|release-validated|services-starting|final-config-pending|\
final-config-published|final-services-starting)
      # The inhibitor may or may not have been removed when power was lost.
      ;;
    services-started)
      remove_install_start_pending
      discard_install_journal "$INSTALL_COMMITTED_DIR" committed
      echo "Recovery completed; committed services had already started" >&2
      return 0
      ;;
    *) echo "Unsupported committed installation phase: $phase" >&2; return 1 ;;
  esac

  if [[ "$TRANSACTION_MODE" == upgrade ]]; then
    complete_committed_upgrade
    echo "Recovery completed; committed Miningcore upgrade was validated and started" >&2
  else
    complete_committed_install
    echo "Recovery completed; committed services were validated and started" >&2
  fi
}

print_summary() {
  cat <<EOF

Installation complete.

Profile: ${POOL_MODE}
Miningcore: /opt/miningcore
Miningcore config: /etc/miningcore/config.json
Multiflex Core: /opt/multiflexcoin
Multiflex config: /etc/multiflexcoin/multiflex.conf

Services are started automatically by the installer.

Check status:
  sudo systemctl status multiflexd --no-pager
  sudo systemctl status miningcore --no-pager
  journalctl -u multiflexd -f
  journalctl -u miningcore -f

MFLEX RPC user: ${MFLEX_RPC_USER}
MFLEX RPC port: ${MFLEX_RPC_PORT}
Miningcore pool port: ${MININGCORE_POOL_PORT:-3333}
Log/backup retention: ${POOL_RETENTION_DAYS:-30} days
Maintenance timer: aalnase-pool-maintenance.timer (daily VACUUM ANALYZE + cleanup)
WebUI install requested: ${INSTALL_WEBUI:-false}
WebUI domain: ${WEBUI_DOMAIN:-not configured}
Let's Encrypt email: ${LETSENCRYPT_EMAIL:-not configured}

Validated MFLEX pool address: ${MFLEX_POOL_ADDRESS:-unknown}
Wallets and payout addresses are never created or changed by this installer.
EOF
}

main() {
  trap installer_exit_handler EXIT
  require_root
  require_exact_ubuntu_24_04
  require_amd64
  if [[ "${1:-}" == --recover ]]; then
    [[ "$#" == 1 ]] || { echo "--recover accepts no additional arguments" >&2; exit 1; }
    recover_install_transaction
  fi
  if [[ "${1:-}" == --upgrade-miningcore ]]; then
    [[ "$#" == 2 ]] || { echo "--upgrade-miningcore requires one absolute reviewed bundle directory" >&2; exit 1; }
    preflight_and_upgrade_reviewed_release_bundle "$2"
    exit 0
  fi
  [[ "$#" == 0 ]] || { echo "Unknown installer argument: $1" >&2; exit 1; }
  ask_pool_mode
  ask_webui_settings
  validate_install_settings
  install_base_packages
  begin_install_transaction
  set_transaction_state MFLEX_POOL_ADDRESS mflex-pool-address "$MFLEX_POOL_ADDRESS"
  set_transaction_state MFLEX_POOL_WALLET_NAME mflex-pool-wallet-name "${MFLEX_POOL_WALLET_NAME:-poolwallet}"
  set_transaction_state WEBUI_DOMAIN webui-domain "${WEBUI_DOMAIN:-}"
  set_transaction_state WEBUI_ROOT webui-root "${WEBUI_ROOT:-/var/www/miningcore-webui}"
  install_transaction_inhibitors
  stop_pool_services_for_transaction
  install_postgresql18
  setup_users
  setup_postgres_schema
  build_install_miningcore
  build_install_multiflexcoin
  generate_multiflex_conf
  install_systemd_units
  configure_firewall_hardening
  configure_retention_and_maintenance
  generate_miningcore_config
  if [[ "${INSTALL_WEBUI:-false}" == "true" ]]; then
    set_transaction_state WEBUI_STATE webui-state starting
    WEBUI_DOMAIN="$WEBUI_DOMAIN" WEBUI_ROOT="${WEBUI_ROOT:-/var/www/miningcore-webui}" \
      WEBUI_TRANSACTION_OWNER=parent WEBUI_TRANSACTION_DIR="$INSTALL_TRANSACTION_DIR/webui" \
      bash "$REPO_ROOT/contrib/install/install-webui-static.sh" --prepare
    set_transaction_state WEBUI_STATE webui-state active
  fi
  apply_pending_postgres_migrations
  activate_pending_releases
  commit_install_transaction
  complete_committed_install
  print_summary
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  main "$@"
fi
