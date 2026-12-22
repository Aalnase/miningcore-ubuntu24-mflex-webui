#!/usr/bin/env python3
"""Create a fail-closed DGB four-port Miningcore candidate configuration."""

from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path

DGB_POOL_ID = "digibyte"
EXPECTED_PORTS = ["4132", "4133", "4134", "4135"]
PFX_PATH = "/etc/miningcore/tls/stratum.pfx"


def vardiff(min_diff: float) -> dict:
    return {
        "minDiff": min_diff,
        "maxDiff": None,
        "targetTime": 10.43,
        "retargetTime": 90,
        "variancePercent": 15,
        "fastRetargetShares": 8,
        "fastRetargetShareRateMultiplier": 5,
    }


def endpoint(name: str, difficulty: float, min_diff: float, tls: bool, password: str) -> dict:
    result = {
        "listenAddress": "0.0.0.0",
        "name": name,
        "difficulty": difficulty,
        "varDiff": vardiff(min_diff),
        "connectionRateLimit": {
            "windowSeconds": 10,
            "maxConnectionsPerIp": 30,
        },
        "tls": tls,
    }
    if tls:
        result["tlsPfxFile"] = PFX_PATH
        result["tlsPfxPassword"] = password
    return result


def validate_number(value: object, label: str) -> float:
    parsed = float(str(value))
    if not math.isfinite(parsed) or parsed <= 0:
        raise SystemExit(f"{label} must be finite and positive")
    return parsed


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("source")
    parser.add_argument("output")
    parser.add_argument("--pfx-password-file", required=True)
    args = parser.parse_args()

    source = Path(args.source)
    output = Path(args.output)
    password_file = Path(args.pfx_password_file)
    password = password_file.read_text(encoding="utf-8").strip()
    if len(password) < 32 or any(ch.isspace() for ch in password):
        raise SystemExit("protected PFX password file is invalid")

    data = json.loads(source.read_text(encoding="utf-8"))
    pools = [pool for pool in data.get("pools", []) if pool.get("id") == DGB_POOL_ID]
    if len(pools) != 1:
        raise SystemExit(f"expected exactly one {DGB_POOL_ID} pool, found {len(pools)}")
    pool = pools[0]
    if pool.get("enabled") is not True or pool.get("coin") != "digibyte-sha256":
        raise SystemExit("DGB pilot pool is not enabled digibyte-sha256")
    ports = pool.get("ports")
    if not isinstance(ports, dict) or sorted(ports, key=int) != EXPECTED_PORTS:
        raise SystemExit(f"DGB ports changed; expected {EXPECTED_PORTS}, found {sorted(ports or {}, key=int)}")

    # Existing production measurements include miners below and above 50 TH/s.
    # Retaining these collision-free port numbers avoids unnecessary client churn.
    pool["ports"] = {
        "4132": endpoint("normal-tcp", 2428, 16, False, password),
        "4133": endpoint("normal-tls", 2428, 16, True, password),
        "4134": endpoint("high-end-tcp", 242800, 121400, False, password),
        "4135": endpoint("high-end-tls", 242800, 121400, True, password),
    }
    pool["miningProfile"] = {
        "enabled": True,
        "publicHost": "eu.go-poolmining.com",
        "algorithm": "SHA256D",
        "hashrateUnit": "TH/s",
        "hashrateUnitScale": 1_000_000_000_000,
        "difficultyFactor": 2428,
        "expectedSharesPerSecond": 0.0959,
        "shareInterval": 10.43,
        "highEndThreshold": 50,
        "expertMinimumSharesPerSecond": 0.09,
        "expertMaximumSharesPerSecond": 0.12,
        "expertMinimumObservationSeconds": 1800,
        "expertMinimumAcceptedShares": 180,
    }

    for port, config in pool["ports"].items():
        validate_number(config["difficulty"], f"{port}.difficulty")
        validate_number(config["varDiff"]["minDiff"], f"{port}.minDiff")
        if config["varDiff"]["maxDiff"] is not None:
            raise SystemExit(f"{port}.maxDiff must remain null")
        if "maxDelta" in config["varDiff"]:
            raise SystemExit(f"{port}.maxDelta must remain unset")

    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = output.with_name(f".{output.name}.tmp")
    temporary.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    os.chmod(temporary, 0o640)
    temporary.replace(output)
    print(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
