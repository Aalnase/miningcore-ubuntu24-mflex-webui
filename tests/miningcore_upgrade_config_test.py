#!/usr/bin/env python3
from __future__ import annotations

import copy
import json
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TRANSFORMER = ROOT / "contrib/install/transform-miningcore-upgrade-config.py"


def fixture() -> dict:
    return {
        "paymentProcessing": {"enabled": True, "interval": 600},
        "persistence": {"postgres": {"database": "miningcore", "user": "miningcore", "password": "secret"}},
        "pools": [
            {
                "id": "mflex",
                "enabled": True,
                "paymentProcessing": {
                    "enabled": True,
                    "minimumPayment": 1.0,
                    "payoutOutboxEnabled": True,
                    "payoutIntervalDays": 7,
                },
                "auxPow": {
                    "fbFirstPayouts": {
                        "enabled": True,
                        "minimumPayout": 1,
                        "paymentConfirmations": 1,
                    }
                },
            },
            {
                "id": "hypercoin",
                "enabled": True,
                "paymentProcessing": {"enabled": True, "minimumPayment": 1.0},
            },
            {
                "id": "disabled",
                "enabled": False,
                "paymentProcessing": {"enabled": True, "minimumPayment": 2.0},
            },
        ],
    }


class MiningcoreUpgradeConfigTests(unittest.TestCase):
    def run_transform(self, source: dict, fb_enabled: bool = False,
                      mode: str = "health") -> tuple[subprocess.CompletedProcess[str], dict | None]:
        with tempfile.TemporaryDirectory() as temporary:
            source_path = Path(temporary) / "source.json"
            destination_path = Path(temporary) / "destination.json"
            source_path.write_text(json.dumps(source), encoding="utf-8")
            result = subprocess.run(
                ["python3", str(TRANSFORMER), str(source_path), str(destination_path),
                 "mflex", "1000000000000", str(fb_enabled).lower(), mode],
                check=False,
                capture_output=True,
                text=True,
            )
            output = json.loads(destination_path.read_text(encoding="utf-8")) \
                if destination_path.exists() else None
            return result, output

    def test_only_allowlisted_financial_holds_change(self) -> None:
        original = fixture()
        result, output = self.run_transform(original)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIsNotNone(output)
        assert output is not None
        expected = copy.deepcopy(original)
        expected["pools"][0]["paymentProcessing"]["minimumPayment"] = 1000000000000
        expected["pools"][0]["paymentProcessing"]["enabled"] = False
        expected["pools"][0]["auxPow"]["fbFirstPayouts"]["enabled"] = False
        expected["pools"][1]["paymentProcessing"]["enabled"] = False
        self.assertEqual(expected, output)
        self.assertEqual("secret", output["persistence"]["postgres"]["password"])

    def test_final_mode_restores_payment_booleans_and_enables_durable_outbox(self) -> None:
        original = fixture()
        result, output = self.run_transform(original, mode="final")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIsNotNone(output)
        assert output is not None
        expected = copy.deepcopy(original)
        expected["pools"][0]["paymentProcessing"]["minimumPayment"] = 1000000000000
        expected["pools"][0]["auxPow"]["fbFirstPayouts"]["enabled"] = False
        expected["pools"][1]["paymentProcessing"]["payoutOutboxEnabled"] = True
        self.assertEqual(expected, output)
        self.assertTrue(output["pools"][1]["paymentProcessing"]["enabled"])
        self.assertNotIn("payoutOutboxEnabled", output["pools"][2]["paymentProcessing"])

    def test_final_mode_rejects_unknown_mode(self) -> None:
        result, output = self.run_transform(fixture(), mode="unsafe")
        self.assertNotEqual(0, result.returncode)
        self.assertIsNone(output)

    def test_missing_target_outbox_fails_closed_without_output(self) -> None:
        config = fixture()
        del config["pools"][0]["paymentProcessing"]["payoutOutboxEnabled"]
        result, output = self.run_transform(config)
        self.assertNotEqual(0, result.returncode)
        self.assertIsNone(output)

    def test_changed_fb_minimum_fails_closed_without_output(self) -> None:
        config = fixture()
        config["pools"][0]["auxPow"]["fbFirstPayouts"]["minimumPayout"] = 0.001
        result, output = self.run_transform(config)
        self.assertNotEqual(0, result.returncode)
        self.assertIsNone(output)

    def test_active_pool_without_payment_object_fails_closed(self) -> None:
        config = fixture()
        del config["pools"][1]["paymentProcessing"]
        result, output = self.run_transform(config)
        self.assertNotEqual(0, result.returncode)
        self.assertIsNone(output)

    def test_phase7_activation_requires_explicitly_disabled_source(self) -> None:
        config = fixture()
        result, output = self.run_transform(config, fb_enabled=True, mode="final")
        self.assertNotEqual(0, result.returncode)
        self.assertIsNone(output)

        config["pools"][0]["auxPow"]["fbFirstPayouts"]["enabled"] = False
        config["pools"][0]["paymentProcessing"]["minimumPayment"] = 1000000000000
        config["pools"][1]["paymentProcessing"]["enabled"] = False
        result, output = self.run_transform(config, fb_enabled=True, mode="final")
        self.assertEqual(0, result.returncode, result.stderr)
        assert output is not None
        self.assertTrue(output["pools"][0]["auxPow"]["fbFirstPayouts"]["enabled"])
        self.assertEqual(1000000000000,
            output["pools"][0]["paymentProcessing"]["minimumPayment"])
        self.assertFalse(output["pools"][1]["paymentProcessing"]["enabled"])

    def test_phase7_target_stays_disabled_during_health_then_enables_in_final(self) -> None:
        config = fixture()
        config["pools"][0]["auxPow"]["fbFirstPayouts"]["enabled"] = False

        health_result, health = self.run_transform(config, fb_enabled=True, mode="health")
        final_result, final = self.run_transform(config, fb_enabled=True, mode="final")

        self.assertEqual(0, health_result.returncode, health_result.stderr)
        self.assertEqual(0, final_result.returncode, final_result.stderr)
        assert health is not None and final is not None
        self.assertFalse(health["pools"][0]["auxPow"]["fbFirstPayouts"]["enabled"])
        self.assertTrue(final["pools"][0]["auxPow"]["fbFirstPayouts"]["enabled"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
