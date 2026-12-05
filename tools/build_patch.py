#!/usr/bin/env python3
"""Build a KSUP2 binary delta patch (bsdiff blocks, gzip-compressed).

Requires: pip install bsdiff4
Usage:
  python3 tools/build_patch.py old.exe new.exe out.kspatch --from 1.4.4 --to 1.5.0
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import json
import struct
from pathlib import Path

import bsdiff4.core as bsdiff_core

MAGIC = b"KSUP2\0\0\0"


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def gz(data: bytes) -> bytes:
    return gzip.compress(data, compresslevel=9, mtime=0)


def build(old_path: Path, new_path: Path, out_path: Path, from_version: str, to_version: str) -> dict:
    old = old_path.read_bytes()
    new = new_path.read_bytes()
    control, diff, extra = bsdiff_core.diff(old, new)
    control_gz = gz(control)
    diff_gz = gz(diff)
    extra_gz = gz(extra)

    header = {
        "format": "kspatch",
        "algorithm": "bsdiff-gzip",
        "source_sha256": sha256(old),
        "target_sha256": sha256(new),
        "target_size": len(new),
        "control_length": len(control_gz),
        "diff_length": len(diff_gz),
        "extra_length": len(extra_gz),
        "changed_bytes": len(diff) + len(extra),
    }
    header_bytes = json.dumps(header, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(MAGIC + struct.pack("<I", len(header_bytes)) + header_bytes + control_gz + diff_gz + extra_gz)

    result = {
        "from": from_version,
        "to": to_version,
        "size": out_path.stat().st_size,
        "sha256": sha256(out_path.read_bytes()),
        "source_sha256": header["source_sha256"],
        "target_sha256": header["target_sha256"],
        "target_size": header["target_size"],
        "changed_bytes": header["changed_bytes"],
    }
    print(json.dumps(result, ensure_ascii=False))
    return result


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("old", type=Path)
    ap.add_argument("new", type=Path)
    ap.add_argument("out", type=Path)
    ap.add_argument("--from", dest="from_version", required=True)
    ap.add_argument("--to", dest="to_version", required=True)
    args = ap.parse_args()
    build(args.old, args.new, args.out, args.from_version, args.to_version)


if __name__ == "__main__":
    main()
