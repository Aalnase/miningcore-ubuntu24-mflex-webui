#!/usr/bin/env python3
from __future__ import annotations

import copy
import json
import sys
from pathlib import Path
from typing import Any


def differences(left: Any, right: Any, path: tuple[object, ...] = ()) -> set[tuple[object, ...]]:
    if type(left) is not type(right):
        return {path}
    if isinstance(left, dict):
        keys = set(left) | set(right)
        return set().union(*(differences(left.get(key), right.get(key), path + (key,))
            for key in keys)) if keys else set()
    if isinstance(left, list):
        if len(left) != len(right):
            return {path}
        return set().union(*(differences(a, b, path + (index,))
            for index, (a, b) in enumerate(zip(left, right)))) if left else set()
    return set() if left == right else {path}


def transform(original: dict[str, Any], target_id: str, hold: int,
              fb_enabled: bool, mode: str) -> dict[str, Any]:
    if mode not in {"health", "final"}:
        raise ValueError("upgrade configuration mode must be health or final")
    effective_fb_enabled = fb_enabled if mode == "final" else False
    updated = copy.deepcopy(original)
    if (updated.get("paymentProcessing") or {}).get("enabled") is not True:
        raise ValueError("global payment processing must remain enabled")
    pools = updated.get("pools")
    if not isinstance(pools, list) or not pools:
        raise ValueError("pool list missing")
    target_indexes = [index for index, pool in enumerate(pools) if pool.get("id") == target_id]
    if len(target_indexes) != 1:
        raise ValueError("upgrade target pool must exist exactly once")
    target_index = target_indexes[0]
    target = pools[target_index]
    payment = target.get("paymentProcessing")
    aux = target.get("auxPow")
    fb = (aux or {}).get("fbFirstPayouts")
    if payment is None or payment.get("enabled") is not True or payment.get("payoutOutboxEnabled") is not True:
        raise ValueError("target payout outbox safety is not enabled")
    minimum_payout = fb.get("minimumPayout") if isinstance(fb, dict) else None
    if not isinstance(fb, dict) or not isinstance(fb.get("enabled"), bool) or \
            isinstance(minimum_payout, bool) or not isinstance(minimum_payout, (int, float)) or \
            float(minimum_payout) != 1.0:
        raise ValueError("FB payout safety settings changed")
    if fb_enabled and fb.get("enabled") is not False:
        raise ValueError("FB payout activation requires an explicitly disabled source state")
    payment["minimumPayment"] = hold
    fb["enabled"] = effective_fb_enabled
    for index, pool in enumerate(pools):
        if pool.get("enabled") is not True:
            continue
        other = pool.get("paymentProcessing")
        if not isinstance(other, dict):
            raise ValueError(f"active pool has no paymentProcessing object: {pool.get('id')}")
        if mode == "health":
            other["enabled"] = False
        elif mode == "final" and other.get("enabled") is True:
            other["payoutOutboxEnabled"] = True

    changed_paths = differences(original, updated)
    allowed_paths = set()
    if original["pools"][target_index]["paymentProcessing"].get("minimumPayment") != hold:
        allowed_paths.add(("pools", target_index, "paymentProcessing", "minimumPayment"))
    if original["pools"][target_index]["auxPow"]["fbFirstPayouts"].get("enabled") != effective_fb_enabled:
        allowed_paths.add(("pools", target_index, "auxPow", "fbFirstPayouts", "enabled"))
    for index, pool in enumerate(original["pools"]):
        if pool.get("enabled") is not True:
            continue
        payment = pool.get("paymentProcessing") or {}
        if mode == "health" and payment.get("enabled") is not False:
            allowed_paths.add(("pools", index, "paymentProcessing", "enabled"))
        elif mode == "final" and payment.get("enabled") is True and \
                payment.get("payoutOutboxEnabled") is not True:
            allowed_paths.add(("pools", index, "paymentProcessing", "payoutOutboxEnabled"))
    if changed_paths != allowed_paths:
        raise ValueError(f"unexpected configuration mutation: {changed_paths ^ allowed_paths}")
    return updated


def main() -> int:
    if len(sys.argv) != 7:
        print("usage: transform-miningcore-upgrade-config.py SOURCE DEST TARGET_POOL HOLD_MINIMUM FB_ENABLED MODE", file=sys.stderr)
        return 64
    source, destination, target_id, hold_text, fb_enabled_text, mode = sys.argv[1:]
    if not hold_text.isdigit() or not 1_000_000 <= int(hold_text) <= 999_999_999_999_999_999:
        raise ValueError("hold minimum is outside the accepted range")
    if fb_enabled_text not in {"true", "false"}:
        raise ValueError("FB_ENABLED must be true or false")
    with Path(source).open(encoding="utf-8") as handle:
        original = json.load(handle)
    updated = transform(original, target_id, int(hold_text), fb_enabled_text == "true", mode)
    with Path(destination).open("w", encoding="utf-8") as handle:
        json.dump(updated, handle, indent=2, ensure_ascii=False)
        handle.write("\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
