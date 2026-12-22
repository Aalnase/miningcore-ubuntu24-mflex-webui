#!/usr/bin/env python3
"""Regression tests for failure-atomic Miningcore fresh-schema creation."""

from __future__ import annotations

import os
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
import uuid


ROOT = Path(__file__).resolve().parents[1]
SCHEMA_PATH = ROOT / "src/Miningcore/Persistence/Postgres/Scripts/createdb.sql"


class FreshSchemaAtomicityTests(unittest.TestCase):
    def test_fresh_schema_has_one_explicit_outer_transaction(self) -> None:
        schema = SCHEMA_PATH.read_text(encoding="utf-8")
        sql_lines = [
            line.strip()
            for line in schema.splitlines()
            if line.strip()
            and not line.lstrip().startswith("\\")
            and not line.lstrip().startswith("--")
        ]

        self.assertEqual("BEGIN;", sql_lines[0])
        self.assertEqual("COMMIT;", sql_lines[-1])
        self.assertEqual(1, len(re.findall(r"(?m)^BEGIN;$", schema)))
        self.assertEqual(1, len(re.findall(r"(?m)^COMMIT;$", schema)))
        self.assertLess(schema.index("BEGIN;"), schema.index("CREATE TABLE shares"))
        self.assertLess(schema.rindex("CREATE INDEX"), schema.index("COMMIT;"))

    def test_injected_ddl_failure_rolls_back_and_retry_completes_schema(self) -> None:
        dsn = os.environ.get("FRESH_SCHEMA_TEST_DSN")
        if not dsn:
            self.skipTest("Set FRESH_SCHEMA_TEST_DSN for the PostgreSQL integration test")
        test_role = os.environ.get("FRESH_SCHEMA_TEST_ROLE", "postgres")
        self.assertRegex(test_role, r"^[a-z_][a-z0-9_]*$")

        schema_name = f"fresh_schema_atomicity_{uuid.uuid4().hex}"
        quoted_schema = f'"{schema_name}"'
        original_schema = SCHEMA_PATH.read_text(encoding="utf-8")
        role_statement = 'SET ROLE :"miningcore_role";'
        failure_point = "CREATE INDEX IDX_SHARES_POOL_MINER"
        self.assertIn(role_statement, original_schema)
        self.assertIn(failure_point, original_schema)

        recovery_schema = original_schema.replace(
            role_statement,
            f"{role_statement}\nSET search_path TO {quoted_schema};",
            1,
        )
        failing_schema = recovery_schema.replace(
            failure_point,
            "SELECT 1 / 0; -- intentional regression-test failure\n\n" + failure_point,
            1,
        )

        def psql(*arguments: str, check: bool = True) -> subprocess.CompletedProcess[str]:
            return subprocess.run(
                ["psql", "-X", "--no-psqlrc", "-d", dsn, *arguments],
                check=check,
                capture_output=True,
                text=True,
            )

        psql("-v", "ON_ERROR_STOP=1", "-c", f"CREATE SCHEMA {quoted_schema}")
        temporary_path: str | None = None
        try:
            with tempfile.NamedTemporaryFile(
                mode="w", encoding="utf-8", suffix=".sql", delete=False
            ) as temporary:
                temporary.write(failing_schema)
                temporary_path = temporary.name

            failed = psql(
                "-v",
                "ON_ERROR_STOP=1",
                "-v",
                f"miningcore_role={test_role}",
                "-f",
                temporary_path,
                check=False,
            )
            self.assertNotEqual(0, failed.returncode, "injected SQL failure unexpectedly succeeded")
            self.assertIn(
                "division by zero",
                failed.stderr,
                "schema execution failed before reaching the injected DDL failure",
            )

            probe = psql(
                "-A",
                "-t",
                "-c",
                f"SELECT to_regclass('{schema_name}.shares') IS NULL",
            )
            self.assertEqual(
                "t",
                probe.stdout.strip(),
                "the first table survived a later DDL failure; fresh schema is not atomic",
            )

            Path(temporary_path).write_text(recovery_schema, encoding="utf-8")
            recovered = psql(
                "-v",
                "ON_ERROR_STOP=1",
                "-v",
                f"miningcore_role={test_role}",
                "-f",
                temporary_path,
                check=False,
            )
            self.assertEqual(
                0,
                recovered.returncode,
                f"fresh-schema retry failed after atomic rollback: {recovered.stderr}",
            )
            probe = psql(
                "-A",
                "-t",
                "-c",
                (
                    "SELECT to_regclass('"
                    + schema_name
                    + ".shares') IS NOT NULL AND to_regclass('"
                    + schema_name
                    + ".payout_outbox_reconciliation_audit') IS NOT NULL;"
                ),
            )
            self.assertEqual("t", probe.stdout.strip(), "fresh-schema retry was incomplete")
        finally:
            if temporary_path:
                Path(temporary_path).unlink(missing_ok=True)
            psql("-c", f"DROP SCHEMA IF EXISTS {quoted_schema} CASCADE")


if __name__ == "__main__":
    unittest.main()
