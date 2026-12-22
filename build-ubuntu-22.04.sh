#!/bin/bash
set -euo pipefail

echo "Ubuntu 22.04 is no longer a supported release-build environment; use the digest-pinned Dockerfile or build-ubuntu-24.04.sh" >&2
exit 1
