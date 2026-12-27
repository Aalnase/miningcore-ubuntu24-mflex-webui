# Miningcore Ubuntu 24.04 – MFLEX Mining Pool Installer

Run your own **MFLEX (Multiflex) SOLO mining pool** on Ubuntu 24.04 LTS.
This Miningcore fork includes an installer for one MFLEX pool.

- Build Miningcore for .NET 10 and Multiflex Core from source.
- Set up PostgreSQL 18, systemd services, log rotation and database maintenance.
- Choose a home setup for testing or a public pool for miners.
- Optionally serve a basic static WebUI with Nginx and enable HTTPS with Let's Encrypt.

The installer configures **MFLEX only**. Other coins require manual setup.
The optional WebUI is a starting point for your own site, not the custom GO-POOLMINING portal.

> **Looking for a ready-to-use mining pool instead?** Visit [GO-POOLMINING](https://eu.go-poolmining.com/).

The easiest path is the **bare-metal Ubuntu installer**. Docker is available for the Miningcore process itself, but Docker does **not** currently install the full MFLEX daemon + PostgreSQL + WebUI stack for you.

---

## Quick install: MFLEX server

Use this on a fresh Ubuntu 24.04 LTS VPS/server.

```bash
apt update
apt install -y git ca-certificates
git clone https://github.com/Aalnase/miningcore-ubuntu24-mflex-webui.git
cd miningcore-ubuntu24-mflex-webui
sudo ./contrib/install/install-ubuntu-24.04.sh
```

The installer asks for:

```text
Pool mode [home]:
```

Choose:

- `public` for a public internet pool
- `home` for a LAN/home test pool

If WebUI is enabled, it also asks for:

```text
WebUI domain/subdomain:
Let's Encrypt email:
```

Example non-interactive public install with WebUI/HTTPS:

```bash
sudo POOL_MODE=public \
  INSTALL_WEBUI=true \
  WEBUI_DOMAIN=pool.example.com \
  LETSENCRYPT_EMAIL=admin@example.com \
  ./contrib/install/install-ubuntu-24.04.sh
```

For a small VPS, use conservative build parallelism:

```bash
sudo BUILD_JOBS=1 POOL_MODE=public \
  INSTALL_WEBUI=true \
  WEBUI_DOMAIN=pool.example.com \
  LETSENCRYPT_EMAIL=admin@example.com \
  ./contrib/install/install-ubuntu-24.04.sh
```

---

## Requirements

### Operating system

- Ubuntu 24.04 LTS
- root or sudo access
- public IPv4/IPv6 recommended for public pools

### DNS for WebUI/HTTPS

If you want the WebUI with Let's Encrypt HTTPS, point the domain to the server **before** running the installer:

```text
pool.example.com  A  <your-server-ip>
```

Check DNS from the server:

```bash
getent ahostsv4 pool.example.com
```

### Server size

Builds are CPU/RAM heavy because Miningcore native hashing libraries and Multiflex Core are compiled from source.

Recommended for a comfortable install:

- 4+ GB RAM
- 2+ vCPU
- 40+ GB disk

Small VPS minimum:

- 2 GB RAM can work, but use `BUILD_JOBS=1`
- add swap before building if the provider image has none

Example swap setup on a small VPS:

```bash
fallocate -l 4G /swapfile
chmod 600 /swapfile
mkswap /swapfile
swapon /swapfile
```

Make it persistent if desired:

```bash
echo '/swapfile none swap sw 0 0' >> /etc/fstab
```

Why this matters: if the kernel kills the compiler, you will see errors like:

```text
g++: fatal error: Killed signal terminated program cc1plus
```

Then re-run with:

```bash
sudo BUILD_JOBS=1 ./contrib/install/install-ubuntu-24.04.sh
```

---

## What the installer installs

`contrib/install/install-ubuntu-24.04.sh` installs and configures:

- Microsoft .NET 10 SDK/runtime
- native build dependencies
- PostgreSQL 18 and the Miningcore database/schema
- Miningcore under `/opt/miningcore`
- Multiflex Core under `/opt/multiflexcoin`
- `multiflexd.service`
- `miningcore.service`
- generated `/etc/multiflexcoin/multiflex.conf`
- generated `/etc/miningcore/config.json`
- UFW firewall rules
- fail2ban for SSH
- sysctl hardening
- logrotate for Miningcore and Multiflex logs
- daily maintenance timer for PostgreSQL `VACUUM (ANALYZE)` and safe cleanup

When `INSTALL_WEBUI=true`, it also installs:

- Nginx
- Certbot
- a static WebUI under `/var/www/miningcore-webui` unless overridden
- reverse proxy from `/api/` to Miningcore
- Let's Encrypt HTTPS if `WEBUI_ENABLE_HTTPS=true`

---

## Public vs home mode

### `public`

Use for an internet-facing pool.

- payment processing enabled
- higher MFLEX VarDiff defaults
- Stratum opens on port `3333`
- Multiflex P2P opens on port `24200`
- Miningcore API uses WebUI-friendly rate limiting

Current installer config binds the Miningcore API according to profile/config options. For production, keep direct port `4000` closed and expose API only via Nginx `/api/`.

### `home`

Use for local/LAN testing.

- payment processing disabled by default
- lower difficulty defaults
- API localhost-oriented defaults

---

## Important installer options

| Variable | Default | Purpose |
|---|---:|---|
| `POOL_MODE` | prompted / `home` | `public` or `home` |
| `BUILD_JOBS` | CPU count | Build parallelism. Use `1` on small VPS. |
| `INSTALL_WEBUI` | `false` | Set `true` to install Nginx static WebUI. |
| `WEBUI_DOMAIN` | prompted when WebUI enabled | Public domain for WebUI. |
| `LETSENCRYPT_EMAIL` | prompted when HTTPS enabled | Let's Encrypt registration/renewal email. |
| `WEBUI_ENABLE_HTTPS` | `true` | Set `false` only for local/test HTTP. |
| `WEBUI_ROOT` | `/var/www/miningcore-webui` | Web root for static frontend. |
| `WEBUI_TEMPLATE` | bundled template | Custom `index.html` template path. |
| `MININGCORE_POOL_PORT` | `3333` | Public Stratum port. |
| `MFLEX_P2P_PORT` | `24200` | Multiflex P2P port. |
| `MININGCORE_API_RATE_LIMIT` | `300` | API requests/second when rate limiting is enabled. |
| `MFLEX_POOL_ADDRESS` | generated/placeholder depending version | Override pool payout address. |
| `POOL_RETENTION_DAYS` | `30` | Log/backup retention. |
| `ALLOW_PUBLIC_API` | `false` | Opens Miningcore API port `4000`; avoid in production. |

---

## Replace the WebUI with your own

The bundled WebUI is static HTML/CSS/JS. You can replace it without changing Miningcore.

### Option 1: install with your own template

Create your own `index.html` and optionally an `assets/` directory next to it.

Supported placeholders in `index.html`:

```text
__WEBUI_DOMAIN__
__POOL_ID__
__STRATUM_PORT__
```

Example:

```bash
sudo POOL_MODE=public \
  INSTALL_WEBUI=true \
  WEBUI_DOMAIN=pool.example.com \
  LETSENCRYPT_EMAIL=admin@example.com \
  WEBUI_TEMPLATE=/root/my-webui/index.html \
  ./contrib/install/install-ubuntu-24.04.sh
```

If `/root/my-webui/assets/` exists, the WebUI installer copies it to:

```text
/var/www/miningcore-webui/assets/
```

### Option 2: replace files after install

```bash
sudo rsync -a --delete /path/to/my-webui/ /var/www/miningcore-webui/
sudo chown -R www-data:www-data /var/www/miningcore-webui
sudo nginx -t
sudo systemctl reload nginx
```

Keep same-origin API calls pointed at:

```text
/api/
```

Nginx proxies that to Miningcore:

```text
http://127.0.0.1:4000/api/
```

Do **not** expose the coin RPC port or wallet RPC from frontend JavaScript.

---

## Docker

### What Docker supports today

The Dockerfile builds and runs **Miningcore only**.

It does not install/configure for you:

- PostgreSQL
- Multiflex Core daemon
- MFLEX wallet
- Nginx WebUI
- Let's Encrypt
- systemd units
- UFW/fail2ban hardening

For a full turnkey MFLEX pool, use the Ubuntu installer instead.

### Build local image

```bash
docker build -t aalnase-miningcore:mflex .
```

### Run Miningcore container

You must provide an external `config.json`, PostgreSQL, and a running Multiflex daemon reachable from the container.

Example with host networking:

```bash
docker run --rm -it \
  --name aalnase-miningcore \
  --network host \
  -v /path/to/config:/config:ro \
  aalnase-miningcore:mflex
```

The container expects:

```text
/config/config.json
```

### Prebuilt image names

If published for this repo, use GHCR tags under this repository owner/name. Check available packages/tags in GitHub Packages before relying on a tag:

```bash
docker pull ghcr.io/aalnase/miningcore-ubuntu24-mflex-webui:main
```

Older docs may mention `ghcr.io/aalnase/aalnase-miningcore`; that image belongs to the older repository name and may not represent this repo's current installer bundle.

### Docker Compose example

A complete Compose stack must include at least:

- PostgreSQL
- Miningcore
- Multiflex Core
- optionally Nginx/WebUI

This repository does not currently ship a maintained turnkey `docker-compose.yml`. If you need a full Docker stack, treat it as an integration project and verify wallet/RPC/networking carefully before production use.

---

## After install: checks

Services:

```bash
sudo systemctl status multiflexd --no-pager
sudo systemctl status miningcore --no-pager
sudo systemctl status nginx --no-pager   # if WebUI installed
```

Logs:

```bash
journalctl -u multiflexd -f
journalctl -u miningcore -f
```

Miningcore API locally:

```bash
curl http://127.0.0.1:4000/api/pools | python3 -m json.tool | head -80
```

Public WebUI/API:

```bash
curl -I https://pool.example.com/
curl https://pool.example.com/api/pools | python3 -m json.tool | head -80
```

Ports/firewall:

```bash
ss -ltnp
ufw status verbose
```

Expected public ports for a WebUI public pool:

```text
22/tcp    SSH, rate-limited
80/tcp    HTTP / Let's Encrypt redirect
443/tcp   HTTPS WebUI
3333/tcp  Miningcore Stratum
24200/tcp Multiflex P2P
```

Keep closed externally:

```text
26015/tcp Multiflex RPC
4000/tcp  Miningcore API, unless intentionally opened for a test
```

---

## Important files

```text
/opt/miningcore/Miningcore
/etc/miningcore/config.json
/var/log/miningcore/
/var/lib/miningcore/

/opt/multiflexcoin/bin/bitcoind
/opt/multiflexcoin/bin/bitcoin-cli
/usr/local/bin/multiflexd
/usr/local/bin/multiflex-cli
/etc/multiflexcoin/multiflex.conf
/var/lib/multiflexcoin/

/var/www/miningcore-webui/
/etc/nginx/sites-available/miningcore-webui
/etc/letsencrypt/live/<domain>/
```

---

## Updating an installed server

From the checkout:

```bash
cd miningcore-ubuntu24-mflex-webui
git pull
sudo BUILD_JOBS=1 ./contrib/install/install-ubuntu-24.04.sh
```

The installer creates backups of existing generated configs before rewriting them.

If a branch was force-pushed and `git pull` complains about divergence:

```bash
git fetch origin
git reset --hard origin/main
```

Only do this in a clean checkout with no local changes you need to keep.

---

## Troubleshooting

### `createdb.sql: Permission denied`

If you cloned under `/root` and the installer tries to load SQL as the `postgres` user, `postgres` may not be able to traverse `/root`.

Workarounds:

- clone into `/opt/src` or `/usr/local/src`, or
- update to a version of the installer that pipes the SQL file into `psql`, or
- manually run the installer from a path readable/traversable by `postgres`.

### `g++: fatal error: Killed signal terminated program cc1plus`

This is almost always RAM/OOM during native compilation.

Fix:

```bash
sudo BUILD_JOBS=1 ./contrib/install/install-ubuntu-24.04.sh
```

Add swap on very small VPS systems.

### Qt is being built

A headless server should not build Qt. The installer's Multiflex depends step should use:

```bash
NO_QT=1 NO_USDT=1
```

If you see Qt configure/build output, update the repository and remove stale depends build directories:

```bash
git pull
rm -rf /usr/local/src/multiflexcoin/depends/work \
       /usr/local/src/multiflexcoin/depends/x86_64-pc-linux-gnu
sudo BUILD_JOBS=1 ./contrib/install/install-ubuntu-24.04.sh
```

### Let's Encrypt fails

Check:

```bash
getent ahostsv4 pool.example.com
curl -I http://pool.example.com/
ufw status verbose
```

The domain must point to this server, and ports `80`/`443` must be reachable.

### WebUI loads but API fails

Check local Miningcore API:

```bash
curl http://127.0.0.1:4000/api/pools
```

Check Nginx config:

```bash
sudo nginx -t
sudo journalctl -u nginx -n 80 --no-pager
```

---

## Development build only

Manual Miningcore build:

```bash
dotnet publish src/Miningcore/Miningcore.csproj \
  -c Release \
  -p:UseAppHost=true \
  -o build
```

Check output:

```bash
test -x build/Miningcore && echo "Miningcore OK"
ls -lh build/libxelishashv3.so
```

Run manually with your own config:

```bash
./build/Miningcore -c config.json
```

---

## Scope of support

Entries in `coins.json` are templates, not a list of pools installed by this script.
Legacy Lyra2REv2 and Lyra2REv3 are unsupported.

## Disclaimer

This is a custom Miningcore/MFLEX stack. Before production use, verify daemon sync, wallet ownership of the pool payout address, Miningcore startup, Stratum mining, block submission, database writes, and payout behavior in a controlled environment.
