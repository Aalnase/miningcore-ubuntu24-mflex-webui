#!/usr/bin/env python3
"""Canonical identity and portable-copy digests for Miningcore source trees."""

import argparse
import hashlib
import os
import pathlib
import stat
import struct
import subprocess

HEADER = b"MFLEX-CANONICAL-TREE-V2\0"
PORTABLE_HEADER = b"MFLEX-PORTABLE-SOURCE-V1\0"


def git_bytes(root: pathlib.Path, *args: str) -> bytes:
    return subprocess.check_output(["git", *args], cwd=root)


def read_payload(full_path: bytes) -> tuple[bytes, bytes]:
    item_stat = os.lstat(full_path)
    if stat.S_ISREG(item_stat.st_mode):
        mode = b"100755" if item_stat.st_mode & 0o111 else b"100644"
        with open(full_path, "rb") as stream:
            return mode, stream.read()
    if stat.S_ISLNK(item_stat.st_mode):
        payload = os.readlink(full_path)
        return b"120000", payload if isinstance(payload, bytes) else os.fsencode(payload)
    raise SystemExit(f"unsupported source object: {os.fsdecode(full_path)!r}")


def canonical_identity(root: pathlib.Path) -> tuple[str, int, int, int, str]:
    tracked: dict[bytes, tuple[bytes, bytes]] = {}
    for record in git_bytes(root, "ls-files", "--stage", "-z").split(b"\0"):
        if not record:
            continue
        metadata, path = record.split(b"\t", 1)
        mode, object_id, stage = metadata.split(b" ")
        if stage != b"0":
            raise SystemExit(f"unmerged index entry: {path!r}")
        tracked[path] = mode, object_id

    untracked = {
        path
        for path in git_bytes(root, "ls-files", "--others", "--exclude-standard", "-z").split(b"\0")
        if path
    }
    if set(tracked) & untracked:
        raise SystemExit("tracked/untracked overlap")

    entries: list[tuple[bytes, bytes, bytes, bytes, bytes]] = []
    root_bytes = os.fsencode(root)
    for path, (index_mode, object_id) in tracked.items():
        full_path = os.path.join(root_bytes, path)
        if index_mode == b"160000":
            if not os.path.isdir(full_path):
                work_mode = b"000000"
                payload = object_id + b"\0MISSING"
            elif os.path.exists(os.path.join(full_path, b".git")):
                head = git_bytes(pathlib.Path(os.fsdecode(full_path)), "rev-parse", "HEAD").strip()
                dirty = git_bytes(pathlib.Path(os.fsdecode(full_path)), "status", "--porcelain=v1", "-z")
                work_mode = b"160000"
                payload = object_id + b"\0HEAD=" + head + b"\0STATUS=" + dirty
            else:
                work_mode = b"160000"
                payload = object_id + b"\0UNINITIALIZED"
        else:
            try:
                work_mode, payload = read_payload(full_path)
            except FileNotFoundError:
                work_mode, payload = b"000000", b""
        entries.append((path, b"T", index_mode, work_mode, payload))

    for path in untracked:
        work_mode, payload = read_payload(os.path.join(root_bytes, path))
        entries.append((path, b"U", b"------", work_mode, payload))

    encoded = bytearray(HEADER)
    encoded.extend(struct.pack(">Q", len(entries)))
    for path, kind, index_mode, work_mode, payload in sorted(entries, key=lambda item: item[0]):
        encoded.extend(kind + index_mode + work_mode)
        encoded.extend(struct.pack(">Q", len(path)))
        encoded.extend(struct.pack(">Q", len(payload)))
        encoded.extend(path)
        encoded.extend(payload)

    head = git_bytes(root, "rev-parse", "HEAD").decode("ascii").strip()
    return head, len(tracked), len(untracked), len(entries), hashlib.sha256(encoded).hexdigest()


def portable_digest(root: pathlib.Path, inventory: pathlib.Path) -> str:
    paths = [path for path in inventory.read_bytes().split(b"\0") if path]
    if len(paths) != len(set(paths)):
        raise SystemExit("duplicate source inventory entry")

    root_bytes = os.fsencode(root)
    encoded = bytearray(PORTABLE_HEADER)
    encoded.extend(struct.pack(">Q", len(paths)))
    for path in sorted(paths):
        if path.startswith(b"/") or b"\0" in path or any(part == b".." for part in path.split(b"/")):
            raise SystemExit(f"unsafe source inventory path: {path!r}")
        mode, payload = read_payload(os.path.join(root_bytes, path))
        encoded.extend(mode)
        encoded.extend(struct.pack(">Q", len(path)))
        encoded.extend(struct.pack(">Q", len(payload)))
        encoded.extend(path)
        encoded.extend(payload)
    return hashlib.sha256(encoded).hexdigest()


def build_inventory(root: pathlib.Path) -> list[bytes]:
    result: list[bytes] = []

    def collect(repository: pathlib.Path, prefix: bytes) -> None:
        tracked: list[tuple[bytes, bytes]] = []
        for record in git_bytes(repository, "ls-files", "--stage", "-z").split(b"\0"):
            if not record:
                continue
            metadata, path = record.split(b"\t", 1)
            mode, object_id, stage = metadata.split(b" ")
            if stage != b"0":
                raise SystemExit(f"unmerged index entry: {prefix + path!r}")
            tracked.append((path, mode + b" " + object_id))

        for path, metadata in tracked:
            mode, object_id = metadata.split(b" ")
            full_path = pathlib.Path(os.fsdecode(os.path.join(os.fsencode(repository), path)))
            if mode == b"160000":
                if not full_path.exists():
                    continue
                if not full_path.is_dir():
                    raise SystemExit(f"submodule path is not a directory: {prefix + path!r}")
                if not (full_path / ".git").exists():
                    if any(full_path.iterdir()):
                        raise SystemExit(f"uninitialized submodule is not empty: {prefix + path!r}")
                    continue
                head = git_bytes(full_path, "rev-parse", "HEAD").strip()
                status = git_bytes(full_path, "status", "--porcelain=v1", "--untracked-files=all", "-z")
                if head != object_id or status:
                    raise SystemExit(f"submodule must be clean at indexed commit: {prefix + path!r}")
                collect(full_path, prefix + path + b"/")
            else:
                read_payload(os.path.join(os.fsencode(repository), path))
                result.append(prefix + path)

        for path in git_bytes(repository, "ls-files", "--others", "--exclude-standard", "-z").split(b"\0"):
            if path:
                read_payload(os.path.join(os.fsencode(repository), path))
                result.append(prefix + path)

    collect(root, b"")
    if len(result) != len(set(result)):
        raise SystemExit("duplicate expanded build inventory entry")
    return sorted(result)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", type=pathlib.Path)
    parser.add_argument("--digest-only", action="store_true")
    parser.add_argument("--portable-inventory", type=pathlib.Path)
    parser.add_argument("--write-build-inventory", type=pathlib.Path)
    args = parser.parse_args()
    root = args.root.resolve(strict=True)

    if args.write_build_inventory:
        args.write_build_inventory.write_bytes(b"\0".join(build_inventory(root)) + b"\0")
        return
    if args.portable_inventory:
        print(portable_digest(root, args.portable_inventory))
        return

    head, tracked, untracked, records, digest = canonical_identity(root)
    if args.digest_only:
        print(digest)
        return
    print(f"HEAD={head}")
    print(f"tracked={tracked} untracked={untracked} records={records}")
    print(f"canonical_sha256={digest}")


if __name__ == "__main__":
    main()
