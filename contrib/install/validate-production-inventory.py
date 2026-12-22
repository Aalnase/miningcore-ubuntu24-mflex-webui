#!/usr/bin/env python3
"""Fail-closed production semantic inventory validator for reviewed upgrades."""

from __future__ import annotations

import argparse
import base64
import hashlib
import ipaddress
import json
import pathlib
import sys
import urllib.error
import urllib.parse
import urllib.request
from typing import Any

FORMAT = "MFLEX-PRODUCTION-INVENTORY-V2"
REQUIRED_POOL_IDS = ["bch-nmc", "digibyte", "hypercoin", "litecoincash", "mflex"]
ROLE_PARENT = "parent"
ROLE_AUXILIARY = "auxiliary"


def sha256_file(path: pathlib.Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def canonical_endpoint(url: str) -> str:
    parsed = urllib.parse.urlsplit(url)
    if parsed.scheme not in ("http", "https") or parsed.username or parsed.password:
        raise ValueError("daemon endpoint must be credential-free HTTP(S)")
    if parsed.query or parsed.fragment or not parsed.hostname or parsed.port is None:
        raise ValueError("daemon endpoint is incomplete")
    try:
        loopback = ipaddress.ip_address(parsed.hostname).is_loopback
    except ValueError:
        loopback = parsed.hostname == "localhost"
    if not loopback:
        raise ValueError("daemon endpoint must be loopback-only")
    path = parsed.path.rstrip("/")
    host = f"[{parsed.hostname}]" if ":" in parsed.hostname else parsed.hostname
    return f"{parsed.scheme}://{host}:{parsed.port}{path}"


def endpoint_from_parent(daemon: dict[str, Any]) -> str:
    allowed = {"host", "port", "user", "password", "ssl", "http2", "category", "httpPath",
               "zmqBlockNotifySocket", "zmqBlockNotifyTopic"}
    unknown = set(daemon) - allowed
    if unknown:
        raise ValueError(f"unsupported parent daemon configuration fields: {sorted(unknown)}")
    if daemon.get("category") not in (None, ""):
        raise ValueError("categorized parent daemon is not permitted")
    scheme = "https" if daemon.get("ssl") or daemon.get("http2") else "http"
    path = daemon.get("httpPath") or ""
    if path and not path.startswith("/"):
        path = "/" + path
    return canonical_endpoint(f"{scheme}://{daemon.get('host')}:{daemon.get('port')}{path}")


def rpc_call(url: str, user: str, password: str, method: str, params: list[Any]) -> Any:
    payload = json.dumps({"jsonrpc": "1.0", "id": "mflex-inventory-preflight", "method": method,
                          "params": params}, separators=(",", ":")).encode()
    request = urllib.request.Request(url, data=payload, headers={"Content-Type": "application/json"})
    token = base64.b64encode(f"{user}:{password}".encode()).decode()
    request.add_header("Authorization", f"Basic {token}")
    with urllib.request.urlopen(request, timeout=5) as response:
        if response.status != 200:
            raise RuntimeError(f"daemon RPC HTTP status {response.status}")
        body = json.load(response)
    if body.get("error") is not None or "result" not in body:
        raise RuntimeError(f"daemon RPC {method} failed")
    return body["result"]


def wallet_identity(network: str, address: str, info: dict[str, Any], wallet: dict[str, Any]) -> str:
    if len(network) != 64 or any(c not in "0123456789abcdef" for c in network):
        raise ValueError("wallet network identity is invalid")

    def exact_optional_text(value: Any) -> str:
        if value is None:
            return ""
        if not isinstance(value, str) or value != value.strip():
            raise ValueError("wallet ownership identity is unavailable")
        return value

    def exact_optional_hex(value: Any, required_length: int | None = None) -> str:
        value = exact_optional_text(value)
        if value and ((required_length is not None and len(value) != required_length) or
                      len(value) % 2 or any(c not in "0123456789abcdef" for c in value)):
            raise ValueError("wallet ownership identity is unavailable")
        return value

    if not isinstance(address, str) or not address or address != address.strip():
        raise ValueError("wallet ownership identity is unavailable")
    script = exact_optional_hex(info.get("scriptPubKey"))
    descriptor = exact_optional_text(info.get("desc"))
    parent = exact_optional_text(info.get("parent_desc"))
    seed = exact_optional_hex(info.get("hdseedid"))
    fingerprint = exact_optional_hex(info.get("hdmasterfingerprint"), 8)
    wallet_name = wallet.get("walletname")
    wallet_format = wallet.get("format") or ""
    descriptors = "true" if wallet.get("descriptors") is True else \
        "false" if wallet.get("descriptors") is False else "unknown"
    private_keys = "true" if wallet.get("private_keys_enabled") is True else \
        "false" if wallet.get("private_keys_enabled") is False else "unknown"
    if info.get("ismine") is not True or info.get("iswatchonly") is True or not script:
        raise ValueError("wallet ownership identity is unavailable")
    if not isinstance(wallet_name, str) or not wallet_name or wallet_name != wallet_name.strip() or \
            not isinstance(wallet_format, str) or wallet_format != wallet_format.strip() or \
            wallet.get("private_keys_enabled") is False:
        raise ValueError("wallet context identity is unavailable")
    observed = info.get("address")
    if not isinstance(observed, str) or not observed or observed != observed.strip() or observed != address:
        raise ValueError("wallet address does not match configuration")
    values = [network, address, script, descriptor, parent, seed, fingerprint,
              wallet_name, wallet_format, descriptors, private_keys]
    material = "".join(f"{len(value)}:{value}" for value in values)
    return hashlib.sha256(material.encode()).hexdigest()


def strict_inventory(data: dict[str, Any]) -> None:
    if set(data) != {"format", "sourceHead", "sourceSha256", "configSha256", "requiredPoolIds",
                    "daemonIdentities"}:
        raise ValueError("production inventory top-level fields are not exact")
    if data.get("format") != FORMAT:
        raise ValueError("unsupported production inventory format")
    if not isinstance(data.get("requiredPoolIds"), list) or not isinstance(data.get("daemonIdentities"), list):
        raise ValueError("production inventory arrays are invalid")
    required = data["requiredPoolIds"]
    if required != REQUIRED_POOL_IDS:
        raise ValueError("production inventory does not contain the exact required production pool IDs")
    if required != sorted(required) or len(required) != len(set(required)):
        raise ValueError("required pool IDs must be sorted and unique")
    expected_fields = {"poolId", "role", "coinTemplate", "endpoint", "chain", "genesis", "subversion",
                       "protocolVersion", "rewardAddress", "walletId"}
    seen: set[tuple[str, str]] = set()
    for identity in data["daemonIdentities"]:
        if not isinstance(identity, dict) or set(identity) != expected_fields:
            raise ValueError("daemon identity fields are not exact")
        key = (identity["poolId"], identity["role"])
        if key in seen or identity["role"] not in (ROLE_PARENT, ROLE_AUXILIARY):
            raise ValueError("daemon identity key is duplicate or invalid")
        seen.add(key)
        canonical_endpoint(identity["endpoint"])
        if not isinstance(identity["protocolVersion"], int):
            raise ValueError("daemon protocol version must be an integer")
        genesis = identity["genesis"]
        if not isinstance(genesis, str) or len(genesis) != 64 or any(c not in "0123456789abcdef" for c in genesis):
            raise ValueError("daemon genesis identity is invalid")
        wallet_id = identity["walletId"]
        if not isinstance(wallet_id, str) or len(wallet_id) != 64 or any(c not in "0123456789abcdef" for c in wallet_id):
            raise ValueError("daemon wallet identity is invalid")
        if not isinstance(identity["rewardAddress"], str) or not identity["rewardAddress"] or \
                identity["rewardAddress"] != identity["rewardAddress"].strip():
            raise ValueError("daemon reward address is invalid")


def configured_daemons(config: dict[str, Any]) -> dict[tuple[str, str], dict[str, Any]]:
    pools = config.get("pools")
    if not isinstance(pools, list):
        raise ValueError("production config has no pools array")
    result: dict[tuple[str, str], dict[str, Any]] = {}
    for pool in pools:
        pool_id = pool.get("id")
        daemons = pool.get("daemons") or []
        if not isinstance(pool_id, str) or len(daemons) != 1:
            raise ValueError("every reviewed pool must have exactly one parent wallet daemon")
        parent = daemons[0]
        endpoint = endpoint_from_parent(parent)
        result[(pool_id, ROLE_PARENT)] = {
            "coinTemplate": pool.get("coin"), "endpoint": endpoint,
            "rewardAddress": pool.get("address"),
            "user": parent.get("user"), "password": parent.get("password"),
        }
        aux = pool.get("auxPow") or {}
        if aux.get("enabled") is True:
            rpc_url = aux.get("rpcUrl")
            if not isinstance(rpc_url, str):
                raise ValueError("auxiliary daemon RPC URL is absent")
            endpoint = canonical_endpoint(rpc_url)
            result[(pool_id, ROLE_AUXILIARY)] = {
                "coinTemplate": aux.get("coin"), "endpoint": endpoint,
                "rewardAddress": aux.get("rewardAddress"),
                "user": aux.get("rpcUser"), "password": aux.get("rpcPassword"),
            }
    return result


def validate(inventory: dict[str, Any], config: dict[str, Any], expected_source: str,
             expected_head: str, expected_config: str) -> tuple[list[str], int]:
    strict_inventory(inventory)
    if inventory["sourceSha256"] != expected_source or inventory["sourceHead"] != expected_head or \
            inventory["configSha256"] != expected_config:
        raise ValueError("production inventory provenance does not match the reviewed tuple")
    pools = config.get("pools") or []
    pool_ids = sorted(pool.get("id") for pool in pools)
    if pool_ids != inventory["requiredPoolIds"]:
        raise ValueError("configured pool IDs do not exactly match production inventory")
    enabled_pool_ids = sorted(pool.get("id") for pool in pools if pool.get("enabled") is True)
    if enabled_pool_ids != inventory["requiredPoolIds"]:
        raise ValueError("all required production pools must be enabled")
    actual = configured_daemons(config)
    expected = {(item["poolId"], item["role"]): item for item in inventory["daemonIdentities"]}
    if set(actual) != set(expected):
        raise ValueError("configured daemon roles do not exactly match production inventory")
    for key in sorted(expected):
        wanted = expected[key]
        daemon = actual[key]
        if daemon["coinTemplate"] != wanted["coinTemplate"] or daemon["endpoint"] != wanted["endpoint"] or \
                daemon["rewardAddress"] != wanted["rewardAddress"]:
            raise ValueError(f"configured daemon binding mismatch for {key[0]}/{key[1]}")
        if not isinstance(daemon["user"], str) or not isinstance(daemon["password"], str):
            raise ValueError(f"daemon credentials are absent for {key[0]}/{key[1]}")
    for key in sorted(expected):
        wanted = expected[key]
        daemon = actual[key]
        genesis = rpc_call(daemon["endpoint"], daemon["user"], daemon["password"], "getblockhash", [0])
        chain = rpc_call(daemon["endpoint"], daemon["user"], daemon["password"], "getblockchaininfo", [])
        network = rpc_call(daemon["endpoint"], daemon["user"], daemon["password"], "getnetworkinfo", [])
        try:
            address_info = rpc_call(daemon["endpoint"], daemon["user"], daemon["password"],
                                    "getaddressinfo", [daemon["rewardAddress"]])
        except urllib.error.HTTPError as ex:
            if ex.code != 404:
                raise
            address_info = rpc_call(daemon["endpoint"], daemon["user"], daemon["password"],
                                    "validateaddress", [daemon["rewardAddress"]])
        wallet_info = rpc_call(daemon["endpoint"], daemon["user"], daemon["password"],
                               "getwalletinfo", [])
        observed = {
            "chain": chain.get("chain"), "genesis": genesis,
            "subversion": network.get("subversion"), "protocolVersion": network.get("protocolversion"),
            "walletId": wallet_identity(genesis, daemon["rewardAddress"], address_info, wallet_info),
        }
        for field, value in observed.items():
            if value != wanted[field]:
                if field == "walletId":
                    raise ValueError(f"live wallet identity mismatch for {key[0]}/{key[1]}")
                raise ValueError(f"live daemon {field} mismatch for {key[0]}/{key[1]}")
    return pool_ids, len(actual)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("inventory", type=pathlib.Path)
    parser.add_argument("config", type=pathlib.Path)
    parser.add_argument("expected_source")
    parser.add_argument("expected_head")
    parser.add_argument("expected_config")
    args = parser.parse_args()
    if sha256_file(args.config) != args.expected_config:
        raise ValueError("production config digest mismatch")
    inventory = json.loads(args.inventory.read_text(encoding="utf-8"))
    config = json.loads(args.config.read_text(encoding="utf-8"))
    pools, daemon_count = validate(inventory, config, args.expected_source, args.expected_head,
                                   args.expected_config)
    print(f"INVENTORY=EXACT POOLS={','.join(pools)} DAEMONS={daemon_count}")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as exc:
        print(f"production inventory validation failed: {exc}", file=sys.stderr)
        raise SystemExit(1)
