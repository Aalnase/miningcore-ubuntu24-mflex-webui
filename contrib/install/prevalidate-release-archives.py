#!/usr/bin/env python3
"""Prevalidate reviewed source/candidate tarballs before privileged extraction."""

from __future__ import annotations

import argparse
import hashlib
import os
import pathlib
import posixpath
import re
import subprocess
import tarfile
import tempfile
from dataclasses import dataclass

HEX64 = re.compile(r"^[0-9a-f]{64}$")
METADATA = {
    "PAYLOAD-SHA256SUMS",
    "MININGCORE-RELEASE-ATTESTATION",
    "MININGCORE-RELEASE-ATTESTATION.sig",
}


@dataclass(frozen=True)
class ArchiveView:
    root: str
    members: dict[str, tarfile.TarInfo]


def normalized_member(name: str) -> str:
    if not name or name.startswith("/") or "\\" in name or "\x00" in name:
        raise ValueError("unsafe archive member path")
    if any(component in ("", ".", "..") for component in name.split("/")):
        raise ValueError("raw archive path component is unsafe")
    normalized = posixpath.normpath(name)
    if normalized in (".", "..") or normalized.startswith("../"):
        raise ValueError("archive member escapes root")
    return normalized


def inspect_archive(path: pathlib.Path, candidate: bool) -> ArchiveView:
    members: dict[str, tarfile.TarInfo] = {}
    roots: set[str] = set()
    with tarfile.open(path, "r:gz") as archive:
        for member in archive:
            name = normalized_member(member.name)
            if name in members:
                raise ValueError("duplicate normalized archive destination")
            members[name] = member
            root = name.split("/", 1)[0]
            roots.add(root)
            if member.isdev() or member.isfifo() or member.islnk():
                raise ValueError("archive contains forbidden member type")
            if not (member.isdir() or member.isreg() or member.issym()):
                raise ValueError("archive contains unsupported member type")
            relative = name[len(root):].lstrip("/")
            if member.isdir():
                if member.mode & 0o7777 != 0o755:
                    raise ValueError("archive directory mode is unsafe")
                if candidate and relative:
                    raise ValueError("candidate archive must be a flat regular-file payload")
            elif member.isreg():
                if candidate and (not relative or "/" in relative or
                                  re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._+-]*", relative) is None):
                    raise ValueError("candidate archive filename is unsafe or not flat")
                expected_mode = 0o755 if candidate and relative == "Miningcore" else None
                mode = member.mode & 0o7777
                if member.mode != mode or mode & 0o7000:
                    raise ValueError("archive regular-file mode has special bits")
                if expected_mode is not None and mode != expected_mode:
                    raise ValueError("candidate executable mode is unsafe")
                if not candidate and not mode & 0o400:
                    raise ValueError("source regular file is not owner-readable")
                if candidate and relative != "Miningcore" and mode != 0o644:
                    raise ValueError("candidate payload mode is unsafe")
            else:
                if candidate:
                    raise ValueError("candidate archive contains a symlink")
                parent = posixpath.dirname(name)
                target = member.linkname
                if not target or target.startswith("/") or "\\" in target:
                    raise ValueError("unsafe symlink target")
                resolved = posixpath.normpath(posixpath.join(parent, target))
                if resolved != root and not resolved.startswith(root + "/"):
                    raise ValueError("symlink target escapes archive root")
    if len(roots) != 1:
        raise ValueError("archive must have exactly one top-level root")
    root = next(iter(roots))
    root_member = members.get(root)
    if root_member is None or not root_member.isdir() or root_member.mode & 0o7777 != 0o755:
        raise ValueError("archive top-level root is invalid")
    return ArchiveView(root, members)


def relative_non_directories(view: ArchiveView) -> set[str]:
    prefix = view.root + "/"
    return {name[len(prefix):] for name, member in view.members.items()
            if name.startswith(prefix) and not member.isdir()}


def read_member(archive_path: pathlib.Path, view: ArchiveView, relative: str) -> bytes:
    name = view.root + "/" + relative
    member = view.members.get(name)
    if member is None or not member.isreg():
        raise ValueError(f"required regular archive member is absent: {relative}")
    with tarfile.open(archive_path, "r:gz") as archive:
        handle = archive.extractfile(member)
        if handle is None:
            raise ValueError(f"cannot read archive member: {relative}")
        return handle.read()


def scan_regular_members(archive_path: pathlib.Path, view: ArchiveView,
                         retain: frozenset[str] = frozenset()) -> tuple[dict[str, str], dict[str, bytes]]:
    prefix = view.root + "/"
    digests: dict[str, str] = {}
    retained: dict[str, bytes] = {}
    with tarfile.open(archive_path, "r:gz") as archive:
        for member in archive:
            name = normalized_member(member.name)
            if name == view.root or member.isdir() or member.issym():
                continue
            if not member.isreg() or not name.startswith(prefix):
                raise ValueError("archive changed during validation")
            relative = name[len(prefix):]
            handle = archive.extractfile(member)
            if handle is None:
                raise ValueError(f"cannot read archive member: {relative}")
            digest = hashlib.sha256()
            chunks: list[bytes] | None = [] if relative in retain else None
            while True:
                chunk = handle.read(1024 * 1024)
                if not chunk:
                    break
                digest.update(chunk)
                if chunks is not None:
                    chunks.append(chunk)
            digests[relative] = digest.hexdigest()
            if chunks is not None:
                retained[relative] = b"".join(chunks)
    expected = {name[len(prefix):] for name, member in view.members.items() if member.isreg()}
    if set(digests) != expected:
        raise ValueError("archive changed during validation")
    return digests, retained


def validate_source(path: pathlib.Path, inventory_path: pathlib.Path) -> ArchiveView:
    view = inspect_archive(path, candidate=False)
    raw_records = inventory_path.read_bytes().split(b"\0")
    if raw_records and raw_records[-1] == b"":
        raw_records.pop()
    records: dict[str, tuple[str, int, str | None, str | None]] = {}
    ordered_names: list[str] = []
    for raw_record in raw_records:
        fields = raw_record.split(b"\t")
        if len(fields) != 4:
            raise ValueError("source inventory record has invalid field count")
        kind = os.fsdecode(fields[0])
        mode_text = os.fsdecode(fields[1])
        name = os.fsdecode(fields[2])
        fourth = os.fsdecode(fields[3])
        target = fourth if kind == "l" else None
        digest = fourth if kind == "f" else None
        if kind not in ("f", "l") or not re.fullmatch(r"0[0-7]{3}", mode_text):
            raise ValueError("source inventory type or mode is invalid")
        if kind == "f" and re.fullmatch(r"[0-9a-f]{64}", digest or "") is None:
            raise ValueError("source inventory regular-file digest is invalid")
        if normalized_member(name) != name or name.split("/", 1)[0] == view.root:
            raise ValueError("source inventory path is unsafe")
        if target is not None and (not target or target.startswith("/") or "\\" in target or "\t" in target):
            raise ValueError("source inventory symlink target is unsafe")
        if name in records:
            raise ValueError("source inventory path is duplicate")
        records[name] = (kind, int(mode_text, 8), target, digest)
        ordered_names.append(name)
    if not records or ordered_names != sorted(ordered_names, key=os.fsencode):
        raise ValueError("source inventory is empty or unsorted")
    if relative_non_directories(view) != set(records):
        raise ValueError("source archive does not exactly match source inventory")
    expected_directories = {view.root}
    for name in records:
        parent = posixpath.dirname(name)
        while parent:
            expected_directories.add(view.root + "/" + parent)
            parent = posixpath.dirname(parent)
    actual_directories = {name for name, member in view.members.items() if member.isdir()}
    if actual_directories != expected_directories:
        raise ValueError("source archive directory inventory mismatch")
    prefix = view.root + "/"
    content_digests, _retained = scan_regular_members(path, view)
    for name, (kind, mode, target, digest) in records.items():
        member = view.members[prefix + name]
        actual_kind = "f" if member.isreg() else "l" if member.issym() else "?"
        actual_target = member.linkname if member.issym() else None
        if (actual_kind, member.mode & 0o7777, actual_target) != (kind, mode, target):
            raise ValueError(f"source inventory metadata mismatch: {name}")
        if digest is not None and content_digests[name] != digest:
            raise ValueError(f"source inventory content digest mismatch: {name}")
    return view


def verify_signed_payload(payload: bytes, signature: bytes, trust_path: pathlib.Path) -> None:
    with tempfile.TemporaryDirectory(prefix="mflex-release-verify-") as directory:
        root = pathlib.Path(directory)
        allowed, sig = root / "allowed-signers", root / "payload.sig"
        allowed.write_bytes(trust_path.read_bytes())
        sig.write_bytes(signature)
        os.chmod(allowed, 0o600)
        os.chmod(sig, 0o600)
        result = subprocess.run([
            "ssh-keygen", "-Y", "verify", "-f", str(allowed), "-I", "mflex-release",
            "-n", "mflex-miningcore-release", "-s", str(sig),
        ], input=payload, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, check=False)
        if result.returncode != 0:
            raise ValueError("release signature verification failed")


def verify_release_envelope(envelope_path: pathlib.Path, signature_path: pathlib.Path,
                            trust_path: pathlib.Path, expected: dict[str, str]) -> None:
    fields = ("source_sha256", "source_head", "source_archive_sha256", "candidate_sha256", "manifest_sha256",
              "source_inventory_sha256", "production_inventory_sha256")
    payload = ("".join(f"{field}={expected[field]}\n" for field in fields)).encode()
    if envelope_path.read_bytes() != payload:
        raise ValueError("release envelope mismatch")
    verify_signed_payload(payload, signature_path.read_bytes(), trust_path)


def validate_candidate(path: pathlib.Path, trust_path: pathlib.Path, expected_source: str,
                       expected_head: str, expected_manifest: str,
                       expected_source_inventory: str,
                       expected_production_inventory: str) -> ArchiveView:
    view = inspect_archive(path, candidate=True)
    files = relative_non_directories(view)
    retained_names = frozenset({"PAYLOAD-SHA256SUMS", "MININGCORE-RELEASE-ATTESTATION",
                                "MININGCORE-RELEASE-ATTESTATION.sig"})
    content_digests, retained = scan_regular_members(path, view, retained_names)
    manifest = retained["PAYLOAD-SHA256SUMS"]
    if hashlib.sha256(manifest).hexdigest() != expected_manifest:
        raise ValueError("candidate manifest digest mismatch")
    listed: dict[str, str] = {}
    for raw_line in manifest.decode("utf-8").splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})  \./([^/][^\x00]*)", raw_line)
        if match is None:
            raise ValueError("candidate manifest line is unsafe")
        digest, name = match.groups()
        if normalized_member(name) != name or name in listed:
            raise ValueError("candidate manifest path is unsafe or duplicate")
        listed[name] = digest
    if set(listed) != files - METADATA:
        raise ValueError("candidate manifest inventory mismatch")
    for name, digest in listed.items():
        if content_digests[name] != digest:
            raise ValueError(f"candidate payload digest mismatch: {name}")
    attestation = retained["MININGCORE-RELEASE-ATTESTATION"]
    expected_lines = [
        f"source_sha256={expected_source}",
        f"source_head={expected_head}",
        f"manifest_sha256={expected_manifest}",
        f"source_inventory_sha256={expected_source_inventory}",
        f"production_inventory_sha256={expected_production_inventory}",
    ]
    if attestation.decode("utf-8").splitlines() != expected_lines:
        raise ValueError("candidate attestation mismatch")
    signature = retained["MININGCORE-RELEASE-ATTESTATION.sig"]
    verify_signed_payload(attestation, signature, trust_path)
    return view


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("source_archive", type=pathlib.Path)
    parser.add_argument("candidate_archive", type=pathlib.Path)
    parser.add_argument("source_inventory", type=pathlib.Path)
    parser.add_argument("allowed_signers", type=pathlib.Path)
    parser.add_argument("release_envelope", type=pathlib.Path)
    parser.add_argument("release_envelope_signature", type=pathlib.Path)
    parser.add_argument("expected_source")
    parser.add_argument("expected_head")
    parser.add_argument("expected_source_archive")
    parser.add_argument("expected_candidate")
    parser.add_argument("expected_manifest")
    parser.add_argument("expected_source_inventory")
    parser.add_argument("expected_production_inventory")
    args = parser.parse_args()
    expected = {
        "source_sha256": args.expected_source, "source_head": args.expected_head,
        "source_archive_sha256": args.expected_source_archive,
        "candidate_sha256": args.expected_candidate, "manifest_sha256": args.expected_manifest,
        "source_inventory_sha256": args.expected_source_inventory,
        "production_inventory_sha256": args.expected_production_inventory,
    }
    verify_release_envelope(args.release_envelope, args.release_envelope_signature,
                            args.allowed_signers, expected)
    source = validate_source(args.source_archive, args.source_inventory)
    candidate = validate_candidate(args.candidate_archive, args.allowed_signers, args.expected_source,
                                   args.expected_head, args.expected_manifest,
                                   args.expected_source_inventory,
                                   args.expected_production_inventory)
    print(f"ARCHIVES=PREVALIDATED SOURCE_MEMBERS={len(source.members)} "
          f"CANDIDATE_MEMBERS={len(candidate.members)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
