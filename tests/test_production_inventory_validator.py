import copy
import email.message
import hashlib
import importlib.util
import pathlib
import unittest
import urllib.error
from unittest import mock


SCRIPT = pathlib.Path(__file__).parents[1] / "contrib" / "install" / "validate-production-inventory.py"
SPEC = importlib.util.spec_from_file_location("production_inventory", SCRIPT)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("cannot load production inventory validator")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class ProductionInventoryValidatorTests(unittest.TestCase):
    def setUp(self):
        MODULE.REQUIRED_POOL_IDS = ["mflex"]
        self.source = "a" * 64
        self.head = "b" * 40
        self.config_sha = "c" * 64
        self.parent_info = {"address": "mflex-reward", "scriptPubKey": "aa", "ismine": True,
                            "iswatchonly": False, "desc": "parent-desc"}
        self.aux_info = {"address": "fb-reward", "scriptPubKey": "bb", "ismine": True,
                         "iswatchonly": False, "desc": "aux-desc"}
        self.wallet_info = {"walletname": "poolwallet", "format": "bdb", "descriptors": False,
                            "private_keys_enabled": True}
        self.config = {
            "pools": [
                {
                    "id": "mflex",
                    "enabled": True,
                    "coin": "multiflex",
                    "address": "mflex-reward",
                    "daemons": [{
                        "host": "127.0.0.1", "port": 26015, "user": "rpc", "password": "secret",
                        "httpPath": "/wallet/poolwallet",
                        "zmqBlockNotifySocket": "tcp://127.0.0.1:29000",
                        "zmqBlockNotifyTopic": "hashblock",
                    }],
                    "auxPow": {
                        "enabled": True, "coin": "FB",
                        "rpcUrl": "http://127.0.0.1:18332/wallet/poolwallet",
                        "rpcUser": "fb", "rpcPassword": "secret",
                        "rewardAddress": "fb-reward",
                    },
                },
            ],
        }
        self.inventory = {
            "format": MODULE.FORMAT,
            "sourceHead": self.head,
            "sourceSha256": self.source,
            "configSha256": self.config_sha,
            "requiredPoolIds": ["mflex"],
            "daemonIdentities": [
                {
                    "poolId": "mflex", "role": "parent", "coinTemplate": "multiflex",
                    "endpoint": "http://127.0.0.1:26015/wallet/poolwallet", "chain": "main",
                    "genesis": "1" * 64, "subversion": "/Multiflex:2.0.1/", "protocolVersion": 70016,
                    "rewardAddress": "mflex-reward",
                    "walletId": MODULE.wallet_identity("1" * 64, "mflex-reward", self.parent_info,
                                                       self.wallet_info),
                },
                {
                    "poolId": "mflex", "role": "auxiliary", "coinTemplate": "FB",
                    "endpoint": "http://127.0.0.1:18332/wallet/poolwallet", "chain": "main",
                    "genesis": "2" * 64, "subversion": "/Satoshi:0.3.0/", "protocolVersion": 70016,
                    "rewardAddress": "fb-reward",
                    "walletId": MODULE.wallet_identity("2" * 64, "fb-reward", self.aux_info,
                                                       self.wallet_info),
                },
            ],
        }

    def rpc(self, url, _user, _password, method, _params):
        auxiliary = ":18332/" in url
        if method == "getblockhash":
            return ("2" if auxiliary else "1") * 64
        if method == "getblockchaininfo":
            return {"chain": "main"}
        if method == "getnetworkinfo":
            return {"subversion": "/Satoshi:0.3.0/" if auxiliary else "/Multiflex:2.0.1/",
                    "protocolversion": 70016}
        if method == "getaddressinfo":
            return self.aux_info if auxiliary else self.parent_info
        if method == "getwalletinfo":
            return self.wallet_info
        self.fail(f"unexpected method {method}")

    def test_exact_inventory_consumes_all_configured_and_live_identities(self):
        with mock.patch.object(MODULE, "rpc_call", side_effect=self.rpc) as rpc:
            pools, daemons = MODULE.validate(self.inventory, self.config, self.source, self.head,
                                             self.config_sha)
        self.assertEqual(["mflex"], pools)
        self.assertEqual(2, daemons)
        self.assertEqual(10, rpc.call_count)

    def test_legacy_getaddressinfo_404_uses_validateaddress(self):
        def legacy_rpc(url, user, password, method, params):
            if method == "getaddressinfo" and "26015" in url:
                raise urllib.error.HTTPError(url, 404, "not found", email.message.Message(), None)
            if method == "validateaddress" and "26015" in url:
                return self.parent_info
            return self.rpc(url, user, password, method, params)

        with mock.patch.object(MODULE, "rpc_call", side_effect=legacy_rpc) as rpc:
            pools, daemons = MODULE.validate(self.inventory, self.config, self.source, self.head,
                                             self.config_sha)
        self.assertEqual(["mflex"], pools)
        self.assertEqual(2, daemons)
        self.assertTrue(any(call.args[3] == "validateaddress" for call in rpc.call_args_list))

    def test_v1_inventory_is_rejected(self):
        self.inventory["format"] = "MFLEX-PRODUCTION-INVENTORY-V1"
        with self.assertRaisesRegex(ValueError, "unsupported production inventory format"):
            MODULE.validate(self.inventory, self.config, self.source, self.head, self.config_sha)

    def test_reviewed_inventory_cannot_replace_required_pool_set_with_alias(self):
        inventory = copy.deepcopy(self.inventory)
        config = copy.deepcopy(self.config)
        inventory["requiredPoolIds"].append("mflex-alias")
        inventory["requiredPoolIds"].sort()
        inventory["daemonIdentities"].append(copy.deepcopy(inventory["daemonIdentities"][0]))
        inventory["daemonIdentities"][-1]["poolId"] = "mflex-alias"
        config["pools"].append(copy.deepcopy(config["pools"][0]))
        config["pools"][-1]["id"] = "mflex-alias"
        with self.assertRaisesRegex(ValueError, "required production pool IDs"):
            MODULE.validate(inventory, config, self.source, self.head, self.config_sha)

    def test_disabled_required_pool_is_rejected_before_rpc(self):
        self.config["pools"][0]["enabled"] = False
        with mock.patch.object(MODULE, "rpc_call") as rpc:
            with self.assertRaisesRegex(ValueError, "required production pools must be enabled"):
                MODULE.validate(self.inventory, self.config, self.source, self.head, self.config_sha)
        rpc.assert_not_called()

    def test_wallet_path_change_is_rejected_before_rpc(self):
        self.config["pools"][0]["daemons"][0]["httpPath"] = "/wallet/other"
        with mock.patch.object(MODULE, "rpc_call") as rpc:
            with self.assertRaisesRegex(ValueError, "configured daemon binding mismatch"):
                MODULE.validate(self.inventory, self.config, self.source, self.head, self.config_sha)
        rpc.assert_not_called()

    def test_live_network_change_is_rejected(self):
        def changed(url, user, password, method, params):
            if method == "getblockhash" and ":18332/" in url:
                return "9" * 64
            return self.rpc(url, user, password, method, params)

        with mock.patch.object(MODULE, "rpc_call", side_effect=changed):
            with self.assertRaisesRegex(ValueError, "live daemon genesis mismatch"):
                MODULE.validate(self.inventory, self.config, self.source, self.head, self.config_sha)

    def test_reward_address_change_is_rejected_before_rpc(self):
        self.config["pools"][0]["address"] = "other-reward"
        with mock.patch.object(MODULE, "rpc_call") as rpc:
            with self.assertRaisesRegex(ValueError, "configured daemon binding mismatch"):
                MODULE.validate(self.inventory, self.config, self.source, self.head, self.config_sha)
        rpc.assert_not_called()

    def test_live_wallet_change_is_rejected(self):
        self.aux_info["desc"] = "changed-wallet"
        with mock.patch.object(MODULE, "rpc_call", side_effect=self.rpc):
            with self.assertRaisesRegex(ValueError, "wallet identity mismatch"):
                MODULE.validate(self.inventory, self.config, self.source, self.head, self.config_sha)

    def test_uninventoried_pool_alias_is_rejected(self):
        self.config["pools"].append({
            "id": "mflex-legacy", "coin": "multiflex",
            "daemons": [{"host": "127.0.0.1", "port": 26015, "user": "u", "password": "p"}],
        })
        with mock.patch.object(MODULE, "rpc_call") as rpc:
            with self.assertRaisesRegex(ValueError, "pool IDs"):
                MODULE.validate(self.inventory, self.config, self.source, self.head, self.config_sha)
        rpc.assert_not_called()

    def test_wallet_identity_is_mandatory(self):
        info = {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                "iswatchonly": False, "desc": "d"}
        wallet = {"walletname": "poolwallet", "format": "bdb", "descriptors": False,
                  "private_keys_enabled": True}
        self.assertEqual("0b15dcb2c5d0f9e621a51a693e9e1efd3e5cd8e9846194e32a3cfcc1f04ff2b1",
                         MODULE.wallet_identity("1" * 64, "reward", info, wallet))

    def test_legacy_owned_address_without_descriptor_uses_authenticated_wallet_context(self):
        info = {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                "iswatchonly": False}
        wallet = {"walletname": "poolwallet", "private_keys_enabled": True}
        identity = MODULE.wallet_identity("1" * 64, "reward", info, wallet)
        self.assertRegex(identity, r"^[0-9a-f]{64}$")

    def test_wallet_name_is_mandatory(self):
        info = {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                "iswatchonly": False}
        wallet = {"private_keys_enabled": True}
        with self.assertRaisesRegex(ValueError, "wallet context"):
            MODULE.wallet_identity("1" * 64, "reward", info, wallet)

    def test_wallet_with_private_keys_disabled_is_rejected(self):
        info = {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                "iswatchonly": False}
        wallet = {"walletname": "poolwallet", "private_keys_enabled": False}
        with self.assertRaisesRegex(ValueError, "wallet context"):
            MODULE.wallet_identity("1" * 64, "reward", info, wallet)

    def test_wallet_identity_rejects_noncanonical_identity_material(self):
        wallet = {"walletname": "poolwallet", "format": "bdb", "descriptors": False,
                  "private_keys_enabled": True}
        cases = [
            (" reward", {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                         "iswatchonly": False, "desc": "d"}),
            ("reward", {"address": "reward ", "scriptPubKey": "aa", "ismine": True,
                        "iswatchonly": False, "desc": "d"}),
            ("reward", {"address": "reward", "scriptPubKey": "AA", "ismine": True,
                        "iswatchonly": False, "desc": "d"}),
            ("reward", {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                        "iswatchonly": False, "desc": " d"}),
            ("reward", {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                        "iswatchonly": False, "desc": "d", "hdseedid": "A" * 64}),
            ("reward", {"address": "reward", "scriptPubKey": "aa", "ismine": True,
                        "iswatchonly": False, "desc": "d", "hdmasterfingerprint": "AAAAAAAA"}),
        ]
        for address, info in cases:
            with self.subTest(address=address, info=info):
                with self.assertRaises(ValueError):
                    MODULE.wallet_identity("1" * 64, address, info, wallet)

    def test_stale_inventory_source_is_rejected(self):
        with mock.patch.object(MODULE, "rpc_call") as rpc:
            with self.assertRaisesRegex(ValueError, "provenance"):
                MODULE.validate(self.inventory, self.config, "d" * 64, self.head, self.config_sha)
        rpc.assert_not_called()


if __name__ == "__main__":
    unittest.main()
