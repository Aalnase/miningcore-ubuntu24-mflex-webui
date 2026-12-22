# Aalnase Miningcore

Custom Miningcore fork maintained by Aalnase.

This fork is based on Miningcore and includes additional coin-specific integrations and fixes for selected coins, especially MFLEX / Multiflex, XELIS, and ZANO.

Active branch:

    main

There is no separate dev branch required for normal use.

---

## Overview

This repository contains a customized Miningcore version with:

- MFLEX / Multiflex support
- MFLEX-specific pool switch for config.json
- XELIS support fixes
- XELIS HashV3 native library integration
- Automatic build and copy of libxelishashv3.so during dotnet publish
- ZANO-related Miningcore compatibility fixes
- Native source integration under src/Native/
- Repository cleanup to avoid committing production configs, wallets, secrets, logs or database dumps

This fork is intended for operators who need these additional coin integrations on top of Miningcore.

---

## Clone

Clone without checking out mutable branch content, then select the exact full commit
recorded by the reviewed release:

    : "${SOURCE_COMMIT:?Set SOURCE_COMMIT to the reviewed full 40-hex commit}"
    test "$(printf '%s' "$SOURCE_COMMIT" | wc -c)" -eq 40
    case "$SOURCE_COMMIT" in (*[!0-9a-fA-F]*) exit 1;; esac
    git clone --no-checkout https://github.com/Aalnase/miningcore-ubuntu24-mflex-webui.git miningcore
    cd miningcore
    git checkout --detach "$SOURCE_COMMIT"
    test "$(git rev-parse HEAD)" = "$SOURCE_COMMIT"
    git submodule update --init --recursive

---

## Requirements

Build only on exact Ubuntu 24.04 x86-64/amd64 with the package versions enforced by
`build-ubuntu-24.04.sh`. Provision that manifest from an immutable signed snapshot;
the build and installer intentionally never consume mutable host package repositories.
The digest-pinned Dockerfile is the alternative reproducible build environment.

---

## Build

Build and publish Miningcore through the fail-closed Ubuntu 24.04 release script:

    export REVIEWED_SOURCE_SHA256='<64-character digest published with the reviewed release>'
    MININGCORE_SOURCE_SHA256="$REVIEWED_SOURCE_SHA256" ./build-ubuntu-24.04.sh

The script rejects a missing or mismatched digest, copies only the canonical reviewed
source inventory into a `.git`-free build directory, and checks that the source remains
unchanged through the build. It publishes `MININGCORE-PROVENANCE` and a complete
`PAYLOAD-SHA256SUMS` manifest with the binaries.

After a successful build, the output directory should contain:

    build/Miningcore
    build/libxelishashv3.so

Check the build output:

    test -x build/Miningcore && echo "Miningcore OK"
    ls -lh build/libxelishashv3.so
    (cd build && sha256sum --check PAYLOAD-SHA256SUMS)

---

## XELIS HashV3 native integration

This fork includes the XELIS HashV3 native library source under:

    src/Native/libxelishashv3/

The vendored algorithm core at `src/Native/libxelishashv3/xelis_hash_v3.c` is
byte-identical to `C/xelis_hash_v3.c` from
`xelis-project/xelis-hash` commit `148d3e946075eb6a43c082bc9766699248f55f5a`.
`verify-xelis-vendor.sh` pins that upstream core and the reviewed local CMake,
wrapper, SIMD and BLAKE3 build-input manifest; publication fails on drift.

During dotnet publish, the project automatically runs CMake and copies the resulting native library to the publish output:

    build/libxelishashv3.so

Manual copying is no longer required.

This is no longer needed:

    cp -a /tmp/xelis-hash/C/libxelishashv3.so build/

The build integration is handled by:

    src/Miningcore/Miningcore.csproj

---

## MFLEX / Multiflex support

This fork includes support for MFLEX, the ticker for Multiflex.

MFLEX requires coin-specific Miningcore behavior that is not part of standard upstream Miningcore. To keep this fork safe for other SHA256 coins, MFLEX-specific logic is enabled through a pool-level config switch.

For MFLEX pools, add this section to the pool object in config.json:

    "mflex": {
      "enabled": true
    }

Example pool section:

    {
      "id": "mflex",
      "enabled": true,
      "coin": "mflex",
      "address": "YOUR_POOL_WALLET_ADDRESS",

      "mflex": {
        "enabled": true
      }
    }

The important part is:

    "mflex": {
      "enabled": true
    }

When this switch is enabled, the fork applies MFLEX-specific behavior for that pool.

For non-MFLEX coins, do not add the mflex section, or set it to false:

    "mflex": {
      "enabled": false
    }

This keeps other coins compatible with normal Miningcore behavior.

---

A neutral example pool configuration is available at:

    examples/multiflex_pool.json

This file contains placeholder values only. Replace wallet address, RPC user, RPC password, ports and payout settings with your own production values.

## MFLEX notes

MFLEX support is intended for Multiflex nodes and pools that require MFLEX-specific block construction, coinbase handling or block submission behavior.

Use the mflex.enabled switch only for MFLEX pools.

Before running MFLEX in production, test:

- daemon RPC connectivity
- wallet address configuration
- block template creation
- share validation
- block submission
- payouts
- pool startup
- miner connections
- error logs

If MFLEX-specific behavior is not enabled where required, standard Miningcore behavior may not be sufficient for the Multiflex network.

---

## ZANO notes

This fork also contains ZANO-related Miningcore changes.

The ZANO changes are intended to improve compatibility and runtime behavior for ZANO pool operation compared with the upstream base.

Before running ZANO in production, verify:

- daemon RPC configuration
- wallet RPC configuration
- pool address
- coin definition
- block template handling
- share validation
- block submission
- payout behavior

Useful check:

    grep -RIn "Zano\|ZANO\|zano" src examples || true

The exact production configuration depends on your local ZANO daemon, wallet and pool setup.

---

## Configuration and installation

Production configuration files are not included in this repository.

Use your own local `config.json`, or use the Ubuntu 24.04+ bare-metal installer. Docker is optional; Miningcore can run directly under systemd.

Bare-metal installer:

    SOURCE_DIGEST="$(python3 -B contrib/install/canonical-source-v2.py . --digest-only)"
    sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" MFLEX_POOL_ADDRESS=M... ./contrib/install/install-ubuntu-24.04.sh

Non-interactive examples:

    sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=home MFLEX_POOL_ADDRESS=M... ./contrib/install/install-ubuntu-24.04.sh
    sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=public MFLEX_POOL_ADDRESS=M... ./contrib/install/install-ubuntu-24.04.sh
    sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=public MFLEX_POOL_ADDRESS=M... INSTALL_WEBUI=true WEBUI_DOMAIN=test.go-poolmining.com LETSENCRYPT_EMAIL=admin@example.com ./contrib/install/install-ubuntu-24.04.sh

`MININGCORE_SOURCE_SHA256` is mandatory. The installer recomputes it before and
after creating the isolated build copy, rejects any mismatch, and writes source
provenance plus a verified payload checksum manifest into the staged release.

`MFLEX_POOL_ADDRESS` must already belong to the loaded wallet named by
`MFLEX_POOL_WALLET_NAME` (default `poolwallet`). The installer validates that
relationship but never creates, loads, or changes a wallet. This keeps wallet
side effects outside installation rollback.

The installer provides two profiles:

- `home`: localhost API, low starting difficulty, payment processing disabled but SOLO payout scheme preconfigured.
- `public`: public-facing API bind, higher difficulty, payment processing enabled, SOLO payout scheme, and a higher API rate limit (`MININGCORE_API_RATE_LIMIT`, default `300` requests/second) so the WebUI does not trip the old `10/1s` Miningcore default.

The installer also configures daily log rotation, caps journald growth, keeps product-owned pool logs/backups for `POOL_RETENTION_DAYS` days (`30` by default), and enables `aalnase-pool-maintenance.timer` for PostgreSQL `VACUUM (ANALYZE)` plus cleanup restricted to `/root/backups/aalnase-pool`.

Interrupted privileged installs are fail-closed. Run the same parent installer
with only `--recover` when it reports surviving state. An active journal under
`/var/lib/aalnase-pool-installer/transaction` is rolled back; an atomically
committed journal under `/var/lib/aalnase-pool-installer/committed` is resumed
through daemon RPC and wallet-ownership validation before Miningcore is allowed
to start. While that committed validation is pending,
`/var/lib/aalnase-pool-installer/start-pending` inhibits Miningcore and the
maintenance timer across reboots. Recover a standalone WebUI transaction under
`/var/lib/aalnase-pool-webui-installer/transaction` with
`install-webui-static.sh --recover`; its domain and webroot rollback decisions
are stored durably in the root-only journal. Never delete any of these paths
manually.

When `INSTALL_WEBUI=true`, provide `WEBUI_DOMAIN` and `LETSENCRYPT_EMAIL` (or answer the prompts) so the installer can prepare Nginx/Certbot packages, open HTTP/HTTPS firewall ports, and later issue the Let's Encrypt certificate for the frontend domain.

MFLEX installs as a SOLO pool by default: the miner that finds a block receives the block reward. This is enforced by the installer even if the source example is copied from a generic PPLNS Miningcore template.

The installer also builds and installs Multiflex Core from:

    https://github.com/Aalnase/multiflexcoin

See the full guide:

    docs/ubuntu-24.04-bare-metal.md

Example local start after a manual build:

    ./build/Miningcore -c config.json

Example Docker start:

    docker run --rm -it \
      --name aalnase-miningcore \
      --network host \
      -v /path/to/config:/config:ro \
      "${IMAGE}@${IMAGE_DIGEST}"

The container expects the Miningcore configuration at:

    /config/config.json

---


## Branch policy

Use only:

    main

The main branch is the active branch for cloning, building and deployment.

---

## Typical deployment flow

Clone the immutable reviewed source as described in [Clone](#clone); never build a
moving branch tip for production.

Build through the locked, staged release path:

    export REVIEWED_SOURCE_SHA256='<64-character digest published with the reviewed release>'
    MININGCORE_SOURCE_SHA256="$REVIEWED_SOURCE_SHA256" ./build-ubuntu-24.04.sh

Check:

    test -x build/Miningcore && echo "Miningcore OK"
    ls -lh build/libxelishashv3.so
    (cd build && sha256sum --check PAYLOAD-SHA256SUMS)

Run with your local config:

    ./build/Miningcore -c config.json

---

## Docker image

Production deployments must use the immutable digest published with the reviewed release,
not a branch or version tag. Verify the keyless GitHub Actions signature before pulling:

    IMAGE=ghcr.io/aalnase/miningcore-ubuntu24-mflex-webui
    IMAGE_DIGEST=sha256:<64-hex-digest-from-the-reviewed-release>
    RELEASE_TAG=v1.0.0-aalnase
    cosign verify \
      --certificate-oidc-issuer https://token.actions.githubusercontent.com \
      --certificate-identity "https://github.com/Aalnase/miningcore-ubuntu24-mflex-webui/.github/workflows/docker-publish.yml@refs/tags/${RELEASE_TAG}" \
      "${IMAGE}@${IMAGE_DIGEST}"
    docker pull "${IMAGE}@${IMAGE_DIGEST}"

Example run with host networking and an external config directory:

    docker run --rm -it \
      --name aalnase-miningcore \
      --network host \
      -v /path/to/config:/config:ro \
      "${IMAGE}@${IMAGE_DIGEST}"

The container expects the Miningcore configuration at:

    /config/config.json

For production, keep config.json outside the repository and mount it into the container.

---
## Legacy Lyra2 algorithms

`Lyra2REv2` and `Lyra2REv3` are intentionally unsupported in this fork. The old example entries in `coins.json` remain untouched because that file is used as a broad reference/template, but operators should not enable Monacoin or Verge-Lyra pools unless Lyra2 support is explicitly restored and verified against canonical network vectors.

---

## Disclaimer

This is a custom Miningcore fork for selected coin integrations.

Before using it in production, always test your daemon, wallet, pool configuration, native libraries, block submission and payout behavior in a controlled environment.

---
