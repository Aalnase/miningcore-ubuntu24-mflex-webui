#!/bin/bash
set -euo pipefail

# Exact Ubuntu 24.04 build script for Miningcore targeting .NET 10.
# This script never mutates the host package set. Provision these exact packages
# from an immutable signed snapshot (or use the digest-pinned Dockerfile).
require_exact_ubuntu_24_04() {
  . /etc/os-release
  if [[ "${ID:-}" != "ubuntu" || "${VERSION_ID:-}" != "24.04" ]]; then
    echo "This build requires exactly Ubuntu 24.04. Detected: ${PRETTY_NAME:-unknown}" >&2
    exit 1
  fi
}

require_amd64() {
  local machine package_arch
  machine="$(uname -m)"
  package_arch="$(dpkg --print-architecture)"
  if [[ "$machine" != x86_64 || "$package_arch" != amd64 ]]; then
    echo "This build requires x86-64/amd64 because the pinned Blake3 runtime asset is linux-x64" >&2
    exit 1
  fi
}

require_exact_version() {
  local package="$1" expected="$2" actual
  actual="$(dpkg-query -W -f='${Version}' "$package" 2>/dev/null || true)"
  if [[ "$actual" != "$expected" ]]; then
    echo "$package must be exactly $expected (found ${actual:-not installed})" >&2
    exit 1
  fi
}

require_exact_ubuntu_24_04
require_amd64
require_exact_version dotnet-sdk-10.0 10.0.110-0ubuntu1~24.04.1
require_exact_version git 1:2.43.0-1ubuntu7.3
require_exact_version cmake 3.28.3-1build7
require_exact_version clang 1:18.0-59~exp2
require_exact_version ninja-build 1.11.1-2
require_exact_version build-essential 12.10ubuntu1
require_exact_version binutils 2.42-4ubuntu2.10
require_exact_version libssl-dev 3.0.13-0ubuntu3.12
require_exact_version pkg-config 1.8.1-2build1
require_exact_version libboost-all-dev 1.83.0.1ubuntu2
require_exact_version libsodium-dev 1.0.18-1ubuntu0.24.04.1
require_exact_version libzmq5 4.3.5-1build2
require_exact_version libzmq3-dev 4.3.5-1build2
require_exact_version libgmp-dev 2:6.3.0+dfsg-2ubuntu6.1
require_exact_version libc++-dev 1:18.0-59~exp2
require_exact_version zlib1g-dev 1:1.3.dfsg-3.1ubuntu2.1

ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
readonly ROOT
MININGCORE_SOURCE_SHA256="${MININGCORE_SOURCE_SHA256:-}"
readonly MININGCORE_SOURCE_SHA256

if [[ ! "$MININGCORE_SOURCE_SHA256" =~ ^[0-9a-f]{64}$ ]]; then
  echo "MININGCORE_SOURCE_SHA256 must be the reviewed 64-character lowercase canonical source digest" >&2
  exit 1
fi

canonical_source_sha256() {
  PYTHONDONTWRITEBYTECODE=1 python3 -B "$ROOT/contrib/install/canonical-source-v2.py" \
    "$ROOT" --digest-only
}

portable_source_sha256() {
  PYTHONDONTWRITEBYTECODE=1 python3 -B "$ROOT/contrib/install/canonical-source-v2.py" \
    "$1" --portable-inventory "$2"
}

source_sha256="$(canonical_source_sha256)"
if [[ "$source_sha256" != "$MININGCORE_SOURCE_SHA256" ]]; then
  echo "Source does not match reviewed canonical digest: expected $MININGCORE_SOURCE_SHA256, found $source_sha256" >&2
  exit 1
fi
source_head="$(git -C "$ROOT" rev-parse HEAD)"
if [[ ! "$source_head" =~ ^[0-9a-f]{40}$ ]]; then
  echo "Source HEAD is not a full lowercase commit hash" >&2
  exit 1
fi

OUTPUT="$(realpath -m -- "${1:-$ROOT/build}")"
readonly OUTPUT
OUTPUT_PARENT="$(dirname -- "$OUTPUT")"
readonly OUTPUT_PARENT
OUTPUT_NAME="$(basename -- "$OUTPUT")"
readonly OUTPUT_NAME
readonly ROLLBACK="${OUTPUT}.previous"

if [[ "$OUTPUT" == "/" || -z "$OUTPUT_NAME" || "$OUTPUT" == "$ROOT" ]]; then
  echo "Refusing unsafe build output path: $OUTPUT" >&2
  exit 1
fi

mkdir -p -- "$OUTPUT_PARENT"
BUILD_ROOT="$(mktemp -d -- "$OUTPUT_PARENT/.${OUTPUT_NAME}.build.XXXXXXXX")"
BUILD_SOURCE="$BUILD_ROOT/source"
SOURCE_INVENTORY="$BUILD_ROOT/source-files"
STAGE="$(mktemp -d -- "$OUTPUT_PARENT/.${OUTPUT_NAME}.stage.XXXXXXXX")"
PREVIOUS_RELEASE=""
cleanup() {
  local status=$?
  local cleanup_failed=false
  trap - EXIT
  if [[ -n "${BUILD_ROOT:-}" && -e "$BUILD_ROOT" ]]; then
    rm -rf -- "$BUILD_ROOT" || cleanup_failed=true
  fi
  if [[ -n "${STAGE:-}" && -e "$STAGE" ]]; then
    rm -rf -- "$STAGE" || cleanup_failed=true
  fi
  if [[ "$cleanup_failed" == true && "$status" == 0 ]]; then
    status=1
  fi
  exit "$status"
}
trap cleanup EXIT

mkdir -m 0700 -- "$BUILD_SOURCE"
PYTHONDONTWRITEBYTECODE=1 python3 -B "$ROOT/contrib/install/canonical-source-v2.py" \
  "$ROOT" --write-build-inventory "$SOURCE_INVENTORY"
portable_source_sha256="$(portable_source_sha256 "$ROOT" "$SOURCE_INVENTORY")"
tar -C "$ROOT" --null --no-recursion --files-from="$SOURCE_INVENTORY" -cf - \
  | tar -C "$BUILD_SOURCE" -xf -
copied_portable_source_sha256="$(portable_source_sha256 "$BUILD_SOURCE" "$SOURCE_INVENTORY")"
if [[ "$copied_portable_source_sha256" != "$portable_source_sha256" ]]; then
  echo "Copied build source does not match the reviewed source inventory" >&2
  exit 1
fi
source_sha256_after_copy="$(canonical_source_sha256)"
if [[ "$source_sha256_after_copy" != "$source_sha256" ]]; then
  echo "Source changed while preparing the isolated build copy" >&2
  exit 1
fi

printf 'Building into fresh staging directory %s\n' "$STAGE"
(
  cd -- "$BUILD_SOURCE"
  DOTNET_CLI_TELEMETRY_OPTOUT=1 dotnet restore src/Miningcore/Miningcore.csproj --locked-mode
  DOTNET_CLI_TELEMETRY_OPTOUT=1 BUILD_JOBS="${BUILD_JOBS:-$(nproc)}" \
    dotnet publish src/Miningcore/Miningcore.csproj --no-restore -c Release --framework net10.0 -o "$STAGE" \
    -p:DisableGitVersionTask=true -p:Version=1.0.0 -p:AssemblyVersion=1.0.0.0 \
    -p:FileVersion=1.0.0.0 -p:InformationalVersion="1.0.0.0-reviewed.$source_head" \
    -p:RepositoryCommit="$source_head" -p:RepositoryBranch=reviewed-source \
    -p:Deterministic=true -p:ContinuousIntegrationBuild=true -p:PathMap="$BUILD_SOURCE=/src"
)
source_sha256_after_build="$(canonical_source_sha256)"
if [[ "$source_sha256_after_build" != "$source_sha256" ]]; then
  echo "Source changed while building the isolated release" >&2
  exit 1
fi

# Native projects intentionally compile with debug information. Remove debug
# sections and path-dependent GNU build IDs from the release copies only; the
# reviewed source and isolated build tree remain untouched.
find "$STAGE" -mindepth 1 -maxdepth 1 -type f -name '*.so' \
  -exec strip --strip-debug --remove-section=.note.gnu.build-id -- {} +

dotnet_sdk="$(dotnet --version)"
cat > "$STAGE/MININGCORE-PROVENANCE" <<EOF
format=MFLEX-MININGCORE-PROVENANCE-V1
source_head=$source_head
source_sha256=$source_sha256
portable_source_sha256=$copied_portable_source_sha256
dotnet_sdk=$dotnet_sdk
framework=net10.0
configuration=Release
restore=dotnet restore src/Miningcore/Miningcore.csproj --locked-mode
publish=dotnet publish src/Miningcore/Miningcore.csproj --no-restore -c Release --framework net10.0 -p:DisableGitVersionTask=true -p:Version=1.0.0 -p:AssemblyVersion=1.0.0.0 -p:FileVersion=1.0.0.0 -p:InformationalVersion=1.0.0.0-reviewed.$source_head -p:RepositoryCommit=$source_head -p:RepositoryBranch=reviewed-source -p:Deterministic=true -p:ContinuousIntegrationBuild=true -p:PathMap=/isolated-reviewed-source=/src
normalization=strip --strip-debug --remove-section=.note.gnu.build-id on staged native shared objects
EOF
(
  cd -- "$STAGE"
  LC_ALL=C find . -xdev -type f ! -name PAYLOAD-SHA256SUMS -print0 \
    | LC_ALL=C sort -z \
    | xargs -0 -r sha256sum > PAYLOAD-SHA256SUMS
  sha256sum --check PAYLOAD-SHA256SUMS >/dev/null
)
rm -rf -- "$BUILD_ROOT"
BUILD_ROOT=""

mapfile -d '' -t release_entries < <(find "$STAGE" -mindepth 1 -maxdepth 1 -print0)
if ((${#release_entries[@]} == 0)); then
  echo "Refusing to publish an empty release" >&2
  exit 1
fi

for artifact in "${release_entries[@]}"; do
  if [[ -L "$artifact" || ! -f "$artifact" ]]; then
    echo "Release entry is not a regular file: $artifact" >&2
    exit 1
  fi

  link_count="$(stat -c %h -- "$artifact")"
  if [[ "$link_count" != "1" ]]; then
    echo "Release entry has link count $link_count, expected 1: $artifact" >&2
    exit 1
  fi

  mode_hex="$(stat -c %f -- "$artifact")"
  if (( (0x$mode_hex & 06000) != 0 )); then
    echo "Release entry has a set-id bit: $artifact" >&2
    exit 1
  fi
done

EXPECTED_NATIVE_SO=(
  libbeamhash.so
  libblake3_dotnet.so
  libcortexcuckoocycle.so
  libcryptonight.so
  libcryptonote.so
  libdero.so
  libetchash.so
  libethhash.so
  libethhashb3.so
  libfiropow.so
  libkawpow.so
  libmeowpow.so
  libmeraki.so
  libmultihash.so
  libnexapow.so
  libpanthera.so
  libphihash.so
  libprogpowz.so
  librandomarq.so
  librandomx.so
  libsccpow.so
  libubqhash.so
  libverushash.so
  libxelishashv3.so
  libzanonote.so
)

mapfile -t actual_native_so < <(
  find "$STAGE" -mindepth 1 -maxdepth 1 -type f -name '*.so' -printf '%f\n' | LC_ALL=C sort
)
mapfile -t expected_native_so < <(printf '%s\n' "${EXPECTED_NATIVE_SO[@]}" | LC_ALL=C sort)
if ! diff -u \
    <(printf '%s\n' "${expected_native_so[@]}") \
    <(printf '%s\n' "${actual_native_so[@]}"); then
  echo "Published native .so inventory does not match the exact allowlist" >&2
  exit 1
fi

# Make the complete staged payload durable before publishing its directory
# name. Every namespace transition below is followed by a parent-directory
# fsync so a reported success survives power loss.
find "$STAGE" -xdev -type f -exec sync -f -- {} +
sync -f -- "$STAGE"
sync -f -- "$OUTPUT_PARENT"

if [[ -e "$OUTPUT" || -L "$OUTPUT" ]]; then
  rm -rf -- "$ROLLBACK"
  sync -f -- "$OUTPUT_PARENT"
  python3 - "$STAGE" "$OUTPUT" <<'PY'
import ctypes
import os
import sys

AT_FDCWD = -100
RENAME_EXCHANGE = 2
libc = ctypes.CDLL(None, use_errno=True)
renameat2 = libc.renameat2
renameat2.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
renameat2.restype = ctypes.c_int
source, destination = (os.fsencode(value) for value in sys.argv[1:])
if renameat2(AT_FDCWD, source, AT_FDCWD, destination, RENAME_EXCHANGE) != 0:
    error = ctypes.get_errno()
    raise OSError(error, os.strerror(error), sys.argv[2])
PY
  # The exchange succeeded: STAGE now names the previous active release.
  # Relinquish cleanup ownership before any fallible work so interruption can
  # never delete the only rollback copy.
  PREVIOUS_RELEASE="$STAGE"
  STAGE=""
  sync -f -- "$OUTPUT_PARENT"
  if ! mv -T -- "$PREVIOUS_RELEASE" "$ROLLBACK"; then
    printf 'New release is active, but the previous release remains at %s\n' "$PREVIOUS_RELEASE" >&2
    exit 1
  fi
  PREVIOUS_RELEASE=""
  sync -f -- "$OUTPUT_PARENT"
else
  mv -T -- "$STAGE" "$OUTPUT"
  STAGE=""
  sync -f -- "$OUTPUT_PARENT"
fi
printf 'Published %s; previous build is retained at %s\n' "$OUTPUT" "$ROLLBACK"
