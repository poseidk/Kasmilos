#!/usr/bin/env python3
# /// script
# requires-python = ">=3.11"
# dependencies = [
#     "cryptography>=42",
# ]
# ///
"""Ed25519 key generation and signed update manifest creation for Kasmilos.

Run with uv:
    uv run tools/sign-release.py keygen
    uv run tools/sign-release.py sign KasmilosSetup.exe \
        --version 1.0.1 --severity optional \
        --url https://github.com/poseidk/Kasmilos/releases/download/v1.0.1/KasmilosSetup.exe \
        --summary-ru "..." --summary-en "..." \
        --private-key kasmilos-release.key

The private key is stored as a Base64 raw 32-byte Ed25519 seed and must never be committed.
The manifest signature covers canonical JSON (UTF-8, sorted keys, compact separators) of all
manifest fields except manifestSignature. The installer signature covers the 32-byte SHA-256
digest of the installer.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import sys
from pathlib import Path

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey


def b64encode(data: bytes) -> str:
    return base64.b64encode(data).decode("ascii")


def canonical_manifest_bytes(payload: dict) -> bytes:
    return json.dumps(
        payload,
        ensure_ascii=False,
        sort_keys=True,
        separators=(",", ":"),
    ).encode("utf-8")


def load_private_key(path: Path) -> Ed25519PrivateKey:
    if not path.exists():
        raise SystemExit(f"Private key not found: {path}. Run 'keygen' first.")
    text = path.read_text(encoding="utf-8").strip()
    try:
        raw = base64.b64decode(text, validate=True)
    except Exception as exc:  # noqa: BLE001
        raise SystemExit(f"Invalid Base64 private key in {path}: {exc}") from exc
    if len(raw) != 32:
        raise SystemExit(f"Invalid Ed25519 private key length in {path}: {len(raw)} bytes (expected 32)")
    return Ed25519PrivateKey.from_private_bytes(raw)


def cmd_keygen(args: argparse.Namespace) -> int:
    path = Path(args.private_key)
    if path.exists() and not args.force:
        raise SystemExit(f"Private key already exists: {path} (use --force to overwrite)")

    private_key = Ed25519PrivateKey.generate()
    private_raw = private_key.private_bytes(
        encoding=serialization.Encoding.Raw,
        format=serialization.PrivateFormat.Raw,
        encryption_algorithm=serialization.NoEncryption(),
    )
    public_raw = private_key.public_key().public_bytes(
        encoding=serialization.Encoding.Raw,
        format=serialization.PublicFormat.Raw,
    )

    path.write_text(b64encode(private_raw) + "\n", encoding="utf-8")
    try:
        os.chmod(path, 0o600)
    except OSError:
        pass

    print(f"Private key saved to {path} (gitignored, keep it local).")
    print("Public key (Base64) for UpdatePublicKeyBase64:")
    print(b64encode(public_raw))
    return 0


def cmd_sign(args: argparse.Namespace) -> int:
    installer_path = Path(args.installer)
    if not installer_path.is_file():
        raise SystemExit(f"Installer not found: {installer_path}")

    if args.severity not in ("optional", "major", "critical"):
        raise SystemExit(f"Invalid severity: {args.severity}")

    url = args.url.strip()
    if not url.lower().startswith("https://"):
        raise SystemExit(f"Download URL must use https://: {url}")

    private_key = load_private_key(Path(args.private_key))

    installer_bytes = installer_path.read_bytes()
    digest = hashlib.sha256(installer_bytes).digest()
    sha256_hex = digest.hex()
    installer_signature = private_key.sign(digest)

    payload = {
        "version": args.version.strip(),
        "severity": args.severity,
        "downloadUrl": url,
        "sha256": sha256_hex,
        "installerSignature": b64encode(installer_signature),
        "summary": {
            "ru": args.summary_ru,
            "en": args.summary_en,
        },
    }

    manifest_signature = private_key.sign(canonical_manifest_bytes(payload))
    manifest = dict(payload)
    manifest["manifestSignature"] = b64encode(manifest_signature)

    output_path = Path(args.output)
    output_path.write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )

    print(f"Manifest written to {output_path}")
    print(f"Version: {manifest['version']} ({manifest['severity']})")
    print(f"SHA-256: {sha256_hex}")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Kasmilos release signing helper")
    subparsers = parser.add_subparsers(dest="command", required=True)

    keygen = subparsers.add_parser("keygen", help="Generate an Ed25519 key pair")
    keygen.add_argument(
        "--private-key",
        default="kasmilos-release.key",
        help="Path to save the private key (default: kasmilos-release.key)",
    )
    keygen.add_argument("--force", action="store_true", help="Overwrite an existing key file")
    keygen.set_defaults(func=cmd_keygen)

    sign = subparsers.add_parser("sign", help="Sign KasmilosSetup.exe and create manifest.json")
    sign.add_argument("installer", help="Path to KasmilosSetup.exe")
    sign.add_argument("--version", required=True, help='Release version, e.g. "1.0.1"')
    sign.add_argument("--severity", required=True, choices=["optional", "major", "critical"])
    sign.add_argument("--url", required=True, help="Direct download URL of KasmilosSetup.exe")
    sign.add_argument("--summary-ru", required=True, help="Russian release summary")
    sign.add_argument("--summary-en", required=True, help="English release summary")
    sign.add_argument(
        "--private-key",
        default="kasmilos-release.key",
        help="Path to the private key (default: kasmilos-release.key)",
    )
    sign.add_argument("--output", default="manifest.json", help="Output manifest path (default: manifest.json)")
    sign.set_defaults(func=cmd_sign)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    return args.func(args)


if __name__ == "__main__":
    sys.exit(main())
