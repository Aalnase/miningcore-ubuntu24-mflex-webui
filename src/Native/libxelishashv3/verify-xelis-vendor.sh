#!/usr/bin/env bash
set -euo pipefail

SOURCE_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
UPSTREAM_COMMIT=148d3e946075eb6a43c082bc9766699248f55f5a
UPSTREAM_V3_SHA256=c6003e07ca123a863a87543443640534847f10434b01e4d11bdf140a6953490e
VENDORED_BUILD_INPUTS_SHA256=568cdaa8565d42a15dc6359f43d1b8904965aea6e481f163b72d37c79f3c4140

actual_v3=$(sha256sum "$SOURCE_DIR/xelis_hash_v3.c" | cut -d' ' -f1)
if [[ "$actual_v3" != "$UPSTREAM_V3_SHA256" ]]; then
  echo "Xelis HashV3 core differs from pinned upstream commit $UPSTREAM_COMMIT" >&2
  exit 1
fi

actual_tree=$(python3 - "$SOURCE_DIR" <<'PY'
from pathlib import Path
import hashlib
import sys

root = Path(sys.argv[1])
records = []
for path in sorted(root.rglob("*")):
    if not path.is_file() or "build" in path.parts:
        continue
    relative = path.relative_to(root).as_posix()
    if path.suffix.lower() not in {".c", ".h", ".s", ".asm"} and path.name != "CMakeLists.txt":
        continue
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    records.append(f"{relative}\0{digest}\n".encode())
print(hashlib.sha256(b"".join(records)).hexdigest())
PY
)
if [[ "$actual_tree" != "$VENDORED_BUILD_INPUTS_SHA256" ]]; then
  echo "Xelis vendored build inputs do not match the reviewed manifest" >&2
  exit 1
fi
