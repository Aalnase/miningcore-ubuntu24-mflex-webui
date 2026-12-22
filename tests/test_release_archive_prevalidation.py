import importlib.util
import hashlib
import io
import pathlib
import sys
import tarfile
import tempfile
import unittest
from unittest import mock


SCRIPT = pathlib.Path(__file__).parents[1] / "contrib" / "install" / "prevalidate-release-archives.py"
SPEC = importlib.util.spec_from_file_location("prevalidate_release_archives", SCRIPT)
assert SPEC is not None and SPEC.loader is not None
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)


class ReleaseArchivePrevalidationTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()

    def tearDown(self):
        self.temporary.cleanup()

    def make_source(self, directory: pathlib.Path, *, script_mode: int = 0o711,
                    symlink_target: str = "script.sh", extra_files: int = 0) -> tuple[pathlib.Path, pathlib.Path]:
        archive_path = directory / "source.tar.gz"
        inventory_path = directory / "source.inventory"
        with tarfile.open(archive_path, "w:gz") as archive:
            root = tarfile.TarInfo("source")
            root.type = tarfile.DIRTYPE
            root.mode = 0o755
            archive.addfile(root)

            regular = tarfile.TarInfo("source/script.sh")
            regular.mode = script_mode
            payload = b"#!/bin/sh\n"
            regular.size = len(payload)
            archive.addfile(regular, io.BytesIO(payload))

            link = tarfile.TarInfo("source/script-link")
            link.type = tarfile.SYMTYPE
            link.mode = 0o777
            link.linkname = symlink_target
            archive.addfile(link)

        digest = hashlib.sha256(payload).hexdigest().encode()
        inventory_path.write_bytes(
            b"l\t0777\tscript-link\tscript.sh\0f\t0711\tscript.sh\t" + digest + b"\0")
        return archive_path, inventory_path

    def test_source_modes_and_symlink_target_are_inventory_derived(self):
        with tempfile.TemporaryDirectory() as value:
            archive, inventory = self.make_source(pathlib.Path(value))
            view = MODULE.validate_source(archive, inventory)
            self.assertEqual(view.root, "source")

    def test_source_mode_mismatch_is_rejected(self):
        with tempfile.TemporaryDirectory() as value:
            archive, inventory = self.make_source(pathlib.Path(value), script_mode=0o755)
            with self.assertRaisesRegex(ValueError, "inventory metadata mismatch"):
                MODULE.validate_source(archive, inventory)

    def test_source_symlink_target_mismatch_is_rejected(self):
        with tempfile.TemporaryDirectory() as value:
            archive, inventory = self.make_source(pathlib.Path(value), symlink_target="other")
            with self.assertRaisesRegex(ValueError, "inventory metadata mismatch"):
                MODULE.validate_source(archive, inventory)

    def test_source_uninventoried_empty_directory_is_rejected(self):
        _archive, inventory = self.make_source(pathlib.Path(self.temporary.name))
        replacement = pathlib.Path(self.temporary.name) / "empty-dir.tar.gz"
        with tarfile.open(replacement, "w:gz") as updated:
            root = tarfile.TarInfo("root")
            root.type = tarfile.DIRTYPE
            root.mode = 0o755
            updated.addfile(root)
            script = tarfile.TarInfo("root/script.sh")
            script.mode = 0o711
            payload = b"#!/bin/sh\n"
            script.size = len(payload)
            updated.addfile(script, io.BytesIO(payload))
            link = tarfile.TarInfo("root/script-link")
            link.type = tarfile.SYMTYPE
            link.mode = 0o777
            link.linkname = "script.sh"
            updated.addfile(link)
            empty = tarfile.TarInfo("root/unexpected-empty")
            empty.type = tarfile.DIRTYPE
            empty.mode = 0o755
            updated.addfile(empty)
        with self.assertRaisesRegex(ValueError, "directory inventory mismatch"):
            MODULE.validate_source(replacement, inventory)

    def test_candidate_nested_directory_is_rejected_before_extraction(self):
        archive = pathlib.Path(self.temporary.name) / "candidate.tar.gz"
        with tarfile.open(archive, "w:gz") as output:
            root = tarfile.TarInfo("candidate")
            root.type = tarfile.DIRTYPE
            root.mode = 0o755
            output.addfile(root)
            nested = tarfile.TarInfo("candidate/nested")
            nested.type = tarfile.DIRTYPE
            nested.mode = 0o755
            output.addfile(nested)
        with self.assertRaisesRegex(ValueError, "flat"):
            MODULE.inspect_archive(archive, candidate=True)

    def test_source_symlink_escape_is_rejected_before_inventory_match(self):
        with tempfile.TemporaryDirectory() as value:
            archive, inventory = self.make_source(pathlib.Path(value), symlink_target="../../escape")
            with self.assertRaisesRegex(ValueError, "symlink target escapes"):
                MODULE.validate_source(archive, inventory)


    def test_raw_dot_component_is_rejected_before_normalization(self):
        archive = pathlib.Path(self.temporary.name) / "dot-component.tar.gz"
        with tarfile.open(archive, "w:gz") as output:
            root = tarfile.TarInfo("source")
            root.type = tarfile.DIRTYPE
            root.mode = 0o755
            output.addfile(root)
            payload = b"unsafe"
            member = tarfile.TarInfo("source/./payload")
            member.mode = 0o644
            member.size = len(payload)
            output.addfile(member, io.BytesIO(payload))

        with self.assertRaisesRegex(ValueError, "raw archive path component"):
            MODULE.inspect_archive(archive, candidate=False)

    def test_release_envelope_must_bind_candidate_archive(self):
        root = pathlib.Path(self.temporary.name)
        envelope, signature, trust = root / "envelope", root / "envelope.sig", root / "trust"
        expected = {"source_sha256": "a" * 64, "source_head": "b" * 40,
                    "source_archive_sha256": "9" * 64,
                    "candidate_sha256": "c" * 64, "manifest_sha256": "d" * 64,
                    "source_inventory_sha256": "e" * 64, "production_inventory_sha256": "f" * 64}
        envelope.write_text("candidate_sha256=" + "0" * 64 + "\n", encoding="utf-8")
        signature.write_bytes(b"sig")
        trust.write_text("trust", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "release envelope mismatch"):
            MODULE.verify_release_envelope(envelope, signature, trust, expected)

    def test_release_envelope_signature_is_verified(self):
        root = pathlib.Path(self.temporary.name)
        envelope, signature, trust = root / "envelope", root / "envelope.sig", root / "trust"
        expected = {"source_sha256": "a" * 64, "source_head": "b" * 40,
                    "source_archive_sha256": "9" * 64,
                    "candidate_sha256": "c" * 64, "manifest_sha256": "d" * 64,
                    "source_inventory_sha256": "e" * 64, "production_inventory_sha256": "f" * 64}
        fields = ("source_sha256", "source_head", "source_archive_sha256", "candidate_sha256",
                  "manifest_sha256", "source_inventory_sha256", "production_inventory_sha256")
        envelope.write_text("".join(f"{field}={expected[field]}\n" for field in fields), encoding="utf-8")
        signature.write_bytes(b"sig")
        trust.write_text("trust", encoding="utf-8")
        with mock.patch.object(MODULE.subprocess, "run", return_value=mock.Mock(returncode=0)) as verify:
            MODULE.verify_release_envelope(envelope, signature, trust, expected)
        verify.assert_called_once()

    def test_source_validation_scans_compressed_payload_at_most_twice(self):
        root = pathlib.Path(self.temporary.name)
        archive = root / "many-source-files.tar.gz"
        inventory = root / "many-source-files.nul"
        records = []
        with tarfile.open(archive, "w:gz") as output:
            directory = tarfile.TarInfo("source")
            directory.type = tarfile.DIRTYPE
            directory.mode = 0o755
            output.addfile(directory)
            for index in range(32):
                payload = f"payload-{index}".encode()
                name = f"file-{index:02d}"
                member = tarfile.TarInfo(f"source/{name}")
                member.mode = 0o644
                member.size = len(payload)
                output.addfile(member, io.BytesIO(payload))
                records.append(f"f\t0644\t{name}\t{hashlib.sha256(payload).hexdigest()}\0".encode())
        inventory.write_bytes(b"".join(records))
        original = MODULE.tarfile.open
        with mock.patch.object(MODULE.tarfile, "open", wraps=original) as opened:
            MODULE.validate_source(archive, inventory)
        self.assertLessEqual(opened.call_count, 2)

    def test_source_content_digest_mismatch_is_rejected(self):
        with tempfile.TemporaryDirectory() as value:
            archive, inventory = self.make_source(pathlib.Path(value))
            expected = hashlib.sha256(b"#!/bin/sh\n").hexdigest().encode()
            inventory.write_bytes(inventory.read_bytes().replace(expected, b"0" * 64))
            with self.assertRaisesRegex(ValueError, "content digest mismatch"):
                MODULE.validate_source(archive, inventory)


if __name__ == "__main__":
    unittest.main()
