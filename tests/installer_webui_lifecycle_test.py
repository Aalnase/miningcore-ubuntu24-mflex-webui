#!/usr/bin/env python3
"""Executable crash-boundary regressions for the nested WebUI lifecycle."""

from __future__ import annotations

import subprocess
import tempfile
import textwrap
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
INSTALLER = ROOT / "contrib/install/install-ubuntu-24.04.sh"


class NestedWebUiLifecycleTests(unittest.TestCase):
    def run_case(self, setup: str, expected_status: int, expected_state: str) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            script = textwrap.dedent(
                f"""
                source {INSTALLER!s}
                INSTALL_TRANSACTION_DIR={temporary!s}/transaction
                mkdir -p "$INSTALL_TRANSACTION_DIR"
                WEBUI_DOMAIN=pool.example
                WEBUI_ROOT=/var/www/miningcore-webui
                set_transaction_state() {{
                  local variable="$1" key="$2" value="$3"
                  printf -v "$variable" '%s' "$value"
                  printf '%s\n' "$value" > "$INSTALL_TRANSACTION_DIR/$key"
                }}
                bash() {{
                  [[ "${{@: -1}}" == --rollback ]] || return 97
                  mv -T -- "$INSTALL_TRANSACTION_DIR/webui" \
                    "$INSTALL_TRANSACTION_DIR/.transaction-cleanup"
                }}
                {setup}
                set +e
                rollback_nested_webui_transaction
                status=$?
                set -e
                printf 'status=%s state=%s\n' "$status" "$WEBUI_STATE"
                exit "$status"
                """
            )
            result = subprocess.run(
                ["bash", "-c", script],
                check=False,
                capture_output=True,
                text=True,
            )

        self.assertEqual(expected_status, result.returncode, result.stderr)
        self.assertIn(f"status={expected_status} state={expected_state}", result.stdout)

    def test_starting_without_child_journal_is_durably_rolled_back(self) -> None:
        self.run_case("WEBUI_STATE=starting", 0, "rolled-back")

    def test_starting_with_child_journal_runs_child_rollback(self) -> None:
        self.run_case(
            'WEBUI_STATE=starting; mkdir "$INSTALL_TRANSACTION_DIR/webui"; '
            'chmod 0700 "$INSTALL_TRANSACTION_DIR/webui"',
            0,
            "rolled-back",
        )

    def test_active_with_completed_child_cleanup_is_durably_rolled_back(self) -> None:
        self.run_case(
            'WEBUI_STATE=active; mkdir "$INSTALL_TRANSACTION_DIR/.transaction-cleanup"; '
            'chmod 0700 "$INSTALL_TRANSACTION_DIR/.transaction-cleanup"',
            0,
            "rolled-back",
        )

    def test_active_without_child_evidence_fails_closed(self) -> None:
        self.run_case("WEBUI_STATE=active", 1, "active")

    def test_unsafe_cleanup_marker_fails_closed(self) -> None:
        self.run_case(
            'WEBUI_STATE=starting; ln -s /tmp "$INSTALL_TRANSACTION_DIR/.transaction-cleanup"',
            1,
            "starting",
        )


if __name__ == "__main__":
    unittest.main(verbosity=2)
