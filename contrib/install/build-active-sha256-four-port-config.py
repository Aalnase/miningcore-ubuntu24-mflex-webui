#!/usr/bin/env python3
"""Build the four-port candidate for every non-pilot active SHA256D pool."""

from __future__ import annotations

import argparse
from copy import deepcopy
import json
import math
import os
from pathlib import Path

# Miningcore's BitcoinConstants.Pow2x32 is 2**32. The factor is scoped to
# Bitcoin-family SHA256D templates with the default 1.0 share/hash multipliers.
POW2X32 = 2**32
SHARE_INTERVAL = 10.43
EXPECTED_SPS = 1 / SHARE_INTERVAL
PFX_PATH = "/etc/miningcore/tls/stratum.pfx"
POOL_LAYOUTS = {
    'mflex': (3332, 3333, 3334, 3335),
    # Keep the currently occupied TCP listener stable for reconnecting miners.
    'hypercoin': (3533, 3532, 3534, 3535),
    'litecoincash': (4233, 4232, 4234, 4235),
    'bch-nmc': (4332, 4333, 4334, 4335),
}
EXPECTED_COINS = {
    'mflex': 'multiflex',
    'hypercoin': 'hypercoin',
    'litecoincash': 'litecoin-cash',
    'bch-nmc': 'bitcoin-cash',
}


def vardiff(min_diff: float) -> dict:
    return {
        "minDiff": min_diff,
        "maxDiff": None,
        "targetTime": SHARE_INTERVAL,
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
        "connectionRateLimit": {"windowSeconds": 10, "maxConnectionsPerIp": 30},
        "tls": tls,
    }
    if tls:
        result["tlsPfxFile"] = PFX_PATH
        result["tlsPfxPassword"] = password
    return result


def validate_coin_templates(coins: dict) -> None:
    for pool_id, coin_id in EXPECTED_COINS.items():
        coin = coins.get(coin_id)
        if not isinstance(coin, dict):
            raise SystemExit(f"missing coin template {coin_id} for {pool_id}")
        if coin.get("family") != "bitcoin":
            raise SystemExit(f"{coin_id} is not a Bitcoin-family template")
        for hasher in ("coinbaseHasher", "headerHasher"):
            if (coin.get(hasher) or {}).get("hash", "").lower() != "sha256d":
                raise SystemExit(f"{coin_id}.{hasher} is not SHA256D")
        if coin.get("shareMultiplier") not in (None, 1, 1.0):
            raise SystemExit(f"{coin_id} has a non-default shareMultiplier")
        if coin.get("hashMultiplier") not in (None, 1, 1.0):
            raise SystemExit(f"{coin_id} has a non-default hashMultiplier")


def without_mutable_profile_fields(data: dict) -> dict:
    result = deepcopy(data)
    for pool in result.get("pools", []):
        if pool.get("id") in POOL_LAYOUTS:
            pool.pop("ports", None)
            pool.pop("miningProfile", None)
    return result


def assert_only_expected_changes(before: dict, after: dict) -> None:
    if without_mutable_profile_fields(before) != without_mutable_profile_fields(after):
        raise SystemExit("candidate changed configuration outside selected ports/miningProfile fields")
    before_dgb = [x for x in before.get("pools", []) if x.get("id") == "digibyte"]
    after_dgb = [x for x in after.get("pools", []) if x.get("id") == "digibyte"]
    if len(before_dgb) != 1 or after_dgb != before_dgb:
        raise SystemExit("digibyte pilot configuration changed")
    for pool_id in ("mflex", "bch-nmc"):
        old = next(x for x in before["pools"] if x.get("id") == pool_id)
        new = next(x for x in after["pools"] if x.get("id") == pool_id)
        for field in ("auxes", "paymentProcessing"):
            if old.get(field) != new.get(field):
                raise SystemExit(f"{pool_id}.{field} changed")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("source")
    parser.add_argument("output")
    parser.add_argument("--coins", required=True)
    parser.add_argument("--pfx-password-file", required=True)
    args = parser.parse_args()

    password = Path(args.pfx_password_file).read_text(encoding="utf-8").strip()
    if len(password) < 32 or any(ch.isspace() for ch in password):
        raise SystemExit("protected PFX password file is invalid")
    source = Path(args.source)
    before = json.loads(source.read_text(encoding="utf-8"))
    data = deepcopy(before)
    validate_coin_templates(json.loads(Path(args.coins).read_text(encoding="utf-8")))

    difficulty_factor = round(1_000_000_000_000 * SHARE_INTERVAL / POW2X32)
    if difficulty_factor != 2428 or not math.isclose(EXPECTED_SPS, 0.09587727708533078):
        raise SystemExit("SHA256D factor invariant failed")
    normal_difficulty = difficulty_factor
    high_difficulty = difficulty_factor * 100
    high_minimum = high_difficulty / 2

    pools = {pool.get("id"): pool for pool in data.get("pools", [])}
    if set(POOL_LAYOUTS) - set(pools):
        raise SystemExit("one or more rollout pools are missing")
    if len(pools) != len(data.get("pools", [])):
        raise SystemExit("duplicate pool ids")

    for pool_id, (normal_tcp, normal_tls, high_tcp, high_tls) in POOL_LAYOUTS.items():
        pool = pools[pool_id]
        if pool.get("enabled") is not True or pool.get("coin") != EXPECTED_COINS[pool_id]:
            raise SystemExit(f"{pool_id} identity or enabled state changed")
        expected_ports = sorted(POOL_LAYOUTS[pool_id])
        if sorted(map(int, (pool.get("ports") or {}).keys())) != expected_ports:
            raise SystemExit(f"{pool_id} port set changed")
        pool["ports"] = {
            str(normal_tcp): endpoint("normal-tcp", normal_difficulty, 16, False, password),
            str(normal_tls): endpoint("normal-tls", normal_difficulty, 16, True, password),
            str(high_tcp): endpoint("high-end-tcp", high_difficulty, high_minimum, False, password),
            str(high_tls): endpoint("high-end-tls", high_difficulty, high_minimum, True, password),
        }
        pool["miningProfile"] = {
            "enabled": True,
            "publicHost": "eu.go-poolmining.com",
            "algorithm": "SHA256D",
            "hashrateUnit": "TH/s",
            "hashrateUnitScale": 1_000_000_000_000,
            "difficultyFactor": difficulty_factor,
            "expectedSharesPerSecond": round(EXPECTED_SPS, 4),
            "shareInterval": SHARE_INTERVAL,
            "highEndThreshold": 50,
            "expertMinimumSharesPerSecond": 0.09,
            "expertMaximumSharesPerSecond": 0.12,
            "expertMinimumObservationSeconds": 1800,
            "expertMinimumAcceptedShares": 180,
        }

    assert_only_expected_changes(before, data)
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = output.with_name(f".{output.name}.tmp")
    temporary.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    os.chmod(temporary, 0o640)
    temporary.replace(output)
    print(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
