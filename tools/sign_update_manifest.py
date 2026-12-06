#!/usr/bin/env python3
"""Sign ksu latest.json with the release ECDSA P-256 key.

The payload format must match GaleDL/Services/UpdateSignature.cs:
  ksu-update-v1
  version=...
  url=...
  size=...
  sha256=...
  notes_sha256=...
  patches=N
  patch=from|url|size|sha256|source_sha256|target_sha256|target_size
  ...

Usage:
  python3 tools/sign_update_manifest.py latest.json \
      --key release/keys/ksu-update-private.pem
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
from pathlib import Path

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec


def payload(doc: dict) -> bytes:
    win = doc["files"]["win64"]
    version = str(doc["version"]).strip().lstrip("vV")
    patches = sorted(
        doc.get("patches") or [],
        key=lambda p: (str(p.get("from", "")).strip().lower(), str(p.get("url", "")).strip().lower()),
    )
    lines = [
        "ksu-update-v1",
        f"version={version}",
        f"url={str(win.get('url', '')).strip()}",
        f"size={int(win.get('size', 0))}",
        f"sha256={str(win.get('sha256', '')).strip().lower()}",
        f"notes_sha256={hashlib.sha256(str(doc.get('notes', '')).encode('utf-8')).hexdigest()}",
        f"patches={len(patches)}",
    ]
    for patch in patches:
        lines.append(
            "patch="
            + "|".join([
                str(patch.get("from", "")).strip(),
                str(patch.get("url", "")).strip(),
                str(int(patch.get("size", 0))),
                str(patch.get("sha256", "")).strip().lower(),
                str(patch.get("source_sha256", "")).strip().lower(),
                str(patch.get("target_sha256", "")).strip().lower(),
                str(int(patch.get("target_size", 0))),
            ])
        )
    return ("\n".join(lines) + "\n").encode("utf-8")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("manifest", type=Path)
    ap.add_argument("--key", type=Path, required=True)
    args = ap.parse_args()

    doc = json.loads(args.manifest.read_text(encoding="utf-8"))
    private_key = serialization.load_pem_private_key(args.key.read_bytes(), password=None)
    if not isinstance(private_key, ec.EllipticCurvePrivateKey):
        raise SystemExit("key must be an EC private key")

    body = payload(doc)
    signature = private_key.sign(body, ec.ECDSA(hashes.SHA256()))
    doc["signature_alg"] = "ES256"
    doc["signature"] = base64.b64encode(signature).decode("ascii")
    args.manifest.write_text(json.dumps(doc, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    # Round-trip check with the corresponding public key.
    public_key = private_key.public_key()
    public_key.verify(signature, body, ec.ECDSA(hashes.SHA256()))
    print(f"signed {args.manifest} ({len(signature)} bytes signature)")


if __name__ == "__main__":
    main()
