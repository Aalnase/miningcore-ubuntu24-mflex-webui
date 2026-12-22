# Ubuntu 24.04+ bare-metal install

This fork can run without Docker. The supported bare-metal target is Ubuntu 24.04 or newer with .NET 10 and PostgreSQL 18+.

## What the installer does

`contrib/install/install-ubuntu-24.04.sh` installs and configures:

- .NET 10 SDK/runtime and native build dependencies
- PostgreSQL 18 from the official PostgreSQL APT repository when Ubuntu does not provide it
- the Miningcore PostgreSQL role/database/schema
- Aalnase Miningcore published to `/opt/miningcore`
- Multiflex Core from `https://github.com/Aalnase/multiflexcoin` built from source and installed to `/opt/multiflexcoin`
- `multiflexd.service` and `miningcore.service`
- a generated MFLEX pool config at `/etc/miningcore/config.json`
- log rotation for Miningcore and Multiflex logs with 30-day default retention
- a daily maintenance timer for PostgreSQL `VACUUM (ANALYZE)` and safe cleanup of stale pool temp/backups

`coins.json` is intentionally left untouched. It remains a broad example catalog from which operators can copy the coin definitions they actually need.

## Public pool vs home pool

The installer asks for one of two profiles:

- `public`: intended for a public internet pool. Payment processing is enabled, API rate limiting is enabled at a WebUI-friendly default of `300` requests/second, and the pool uses higher default difficulty.
- `home`: intended for a home/LAN pool. Payment processing is disabled by default, API binds to localhost, API rate limiting is disabled, and the pool starts with lower difficulty.

Override the rate-limit default if needed with `MININGCORE_API_RATE_LIMIT=<requests-per-second>`.
Override the retention window if needed with `POOL_RETENTION_DAYS=<days>`; the default is `30`.

If WebUI installation is enabled later with `INSTALL_WEBUI=true`, the installer requires a public `WEBUI_DOMAIN` and, when HTTPS is enabled, `LETSENCRYPT_EMAIL`. If those variables are not supplied non-interactively, the installer prompts for them so Certbot/Let's Encrypt can issue the certificate correctly.

Run interactively:

```bash
SOURCE_DIGEST="$(python3 -B contrib/install/canonical-source-v2.py . --digest-only)"
sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" ./contrib/install/install-ubuntu-24.04.sh
```

Or non-interactively:

```bash
sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=home ./contrib/install/install-ubuntu-24.04.sh
sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=public MFLEX_POOL_ADDRESS=M... ./contrib/install/install-ubuntu-24.04.sh
sudo MININGCORE_SOURCE_SHA256="$SOURCE_DIGEST" POOL_MODE=public INSTALL_WEBUI=true WEBUI_DOMAIN=test.go-poolmining.com LETSENCRYPT_EMAIL=admin@example.com ./contrib/install/install-ubuntu-24.04.sh
```

The source digest is mandatory and binds the isolated build copy to the exact
reviewed tracked and non-ignored untracked tree. Each staged Miningcore release
also contains `MININGCORE-PROVENANCE` and a verified `PAYLOAD-SHA256SUMS` file.

## Important files

- Miningcore binary: `/opt/miningcore/Miningcore`
- Miningcore config: `/etc/miningcore/config.json`
- Multiflex Core binary: `/opt/multiflexcoin/bin/bitcoind`
- MFLEX alias: `/usr/local/bin/multiflexd`
- Multiflex config: `/etc/multiflexcoin/multiflex.conf`
- Multiflex data: `/var/lib/multiflexcoin`
- Logs: `journalctl -u miningcore -f` and `journalctl -u multiflexd -f`
- Logrotate configs: `/etc/logrotate.d/miningcore` and `/etc/logrotate.d/multiflexcoin`
- Maintenance timer: `aalnase-pool-maintenance.timer`

## After install

The installer configures UFW/fail2ban/sysctl hardening, starts `multiflexd`, waits for RPC, prints the current MFLEX chain data-directory size, creates/loads a `poolwallet`, generates a legacy/base58 MFLEX pool payout address, writes it into `/etc/miningcore/config.json`, enforces MFLEX `payoutScheme: SOLO`, and then starts/restarts Miningcore automatically.

Firewall defaults:

- open/rate-limited: `22/tcp` SSH
- open: `3333/tcp` Miningcore Stratum
- open: `24200/tcp` Multiflex P2P
- closed externally: `26015/tcp` Multiflex RPC
- closed externally by default: `4000/tcp` Miningcore API

For a test system that really needs the Miningcore API public, run the installer with `ALLOW_PUBLIC_API=true`. For production, prefer keeping port 4000 private and exposing only selected endpoints through a reverse proxy.

Maintenance defaults:

- Miningcore file logs in `/var/log/miningcore/*.log` rotate daily, are compressed, and keep `POOL_RETENTION_DAYS` days (`30` by default).
- Multiflex `debug.log` rotates daily with the same retention.
- `systemd-journald` is capped and given the same retention window.
- `aalnase-pool-maintenance.timer` runs daily around 03:20 with randomized delay. It removes stale pool-related temp/build files, removes old `/root/backups/*` directories after the retention window, compresses leftover rotated logs, and runs PostgreSQL `VACUUM (ANALYZE)` on the Miningcore database.
- The cleanup job does **not** delete blockchain data, wallets, PostgreSQL data, or current config files.

Check status:

```bash
sudo systemctl status multiflexd --no-pager
sudo systemctl status miningcore --no-pager
journalctl -u miningcore -f
```

If you want to use a different payout address later, edit `/etc/miningcore/config.json`, replace the pool `address`, and restart Miningcore:

```bash
sudo nano /etc/miningcore/config.json
sudo systemctl restart miningcore
```

## Updating

For a complete reprovision, re-run the normal installer from an updated checkout.

For a reviewed, prebuilt Miningcore-only release, use the narrow upgrade mode. It
requires the canonical source digest, exact Git HEAD, payload-manifest digest,
and hash of the unchanged live config before it creates its transaction journal:

```bash
sudo \
  EXPECTED_UPGRADE_SOURCE_SHA256=<canonical-source-sha256> \
  EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256=<source-archive-sha256> \
  EXPECTED_UPGRADE_SOURCE_HEAD=<40-character-git-head> \
  EXPECTED_UPGRADE_CANDIDATE_SHA256=<candidate-archive-sha256> \
  EXPECTED_UPGRADE_MANIFEST_SHA256=<PAYLOAD-SHA256SUMS-sha256> \
  EXPECTED_UPGRADE_SOURCE_INVENTORY_SHA256=<source-inventory-sha256> \
  EXPECTED_UPGRADE_PRODUCTION_INVENTORY_SHA256=<production-inventory-sha256> \
  EXPECTED_UPGRADE_CONFIG_SHA256=<live-config-sha256> \
  UPGRADE_POOL_ID=mflex \
  UPGRADE_HOLD_MINIMUM=1000000000000 \
  UPGRADE_FB_ENABLED=false \
  ./contrib/install/install-ubuntu-24.04.sh \
    --upgrade-miningcore /root/reviewed-miningcore-release
```

The first health-start must use `UPGRADE_FB_ENABLED=false`. A later controlled
Phase-7 activation may set it to `true` only when the reviewed source config
already contains the explicit disabled state; that activation runs through the
same journal and start inhibitor.

The narrow mode does not install packages, rebuild Multiflex, change firewall
rules, or install the WebUI. It journals the config, schema state, release
pointer, service state, and start inhibitor before mutation. It raises the
target pool's parent-coin payout minimum and disables other active pools'
payment processors while leaving their mining/share paths online. FB's separate
minimum remains exactly `1`.

If power is lost or the command exits with an incomplete journal, recover before
any new installation attempt:

```bash
sudo ./contrib/install/install-ubuntu-24.04.sh --recover
```

An active journal rolls back. A committed journal validates and completes the
reviewed release forward; recovery never guesses between those states.

## Notes

- PostgreSQL 18+ is enforced by Miningcore startup when PostgreSQL persistence is configured.
- The installer does not remove legacy/example coins from `coins.json` by design.
- Multiflex Core still uses upstream Bitcoin binary names internally (`bitcoind`, `bitcoin-cli`); the installer adds `multiflexd` and `multiflex-cli` symlinks for operator convenience.
