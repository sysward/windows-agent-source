#!/usr/bin/env python3
"""Verify an independently signed Windows qualification receipt before stable release."""

import argparse
import base64
from datetime import datetime, timedelta, timezone
import json
import re
import subprocess
import tempfile
from pathlib import Path


CASES = {
    "win11-25h2", "win11-26h2", "server-2019", "server-2022", "server-2025-core",
}
SCHEMA = "sysward.windows.release-qualification/v1"


def verify(encoded_receipt, encoded_signature, public_key, expected, now=None):
    if not 1 <= len(encoded_receipt) <= 4096 or len(encoded_signature) != 88:
        raise ValueError("qualification receipt or signature is missing or oversized")
    receipt = base64.b64decode(encoded_receipt, validate=True)
    signature = base64.b64decode(encoded_signature, validate=True)
    if len(signature) != 64:
        raise ValueError("qualification requires an Ed25519 signature")
    with tempfile.TemporaryDirectory() as temp:
        receipt_path = Path(temp, "receipt.json")
        signature_path = Path(temp, "receipt.sig")
        receipt_path.write_bytes(receipt)
        signature_path.write_bytes(signature)
        subprocess.run(
            ["openssl", "pkeyutl", "-verify", "-pubin", "-inkey", str(public_key),
             "-rawin", "-in", str(receipt_path), "-sigfile", str(signature_path)],
            check=True, capture_output=True,
        )
    evidence = json.loads(receipt)
    if evidence["schema"] != SCHEMA or evidence["repository"] != "sysward/windows-agent-source":
        raise ValueError("qualification receipt has an unexpected schema or repository")
    if any(evidence[key] != value for key, value in expected.items()):
        raise ValueError("qualification receipt does not match the exact Windows candidate")
    cases = evidence["cases"]
    if not isinstance(cases, list) or len(cases) != len(CASES) or set(cases) != CASES:
        raise ValueError("qualification receipt does not cover all five Windows cases")
    if not re.fullmatch("[a-f0-9]{40}", evidence["web_revision"]):
        raise ValueError("qualification receipt has an invalid web revision")
    for name in ("web_image", "cve_image"):
        if not re.fullmatch("sha256:[a-f0-9]{64}", evidence[name]):
            raise ValueError(f"qualification receipt has an invalid {name} digest")
    issued = datetime.fromisoformat(evidence["qualified_at"])
    expires = datetime.fromisoformat(evidence["expires_at"])
    now = now or datetime.now(timezone.utc)
    if not (issued <= now < expires and expires - issued <= timedelta(hours=48)):
        raise ValueError("qualification receipt is expired or outside its approved window")


def main():
    import os

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run", required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--sha256", required=True)
    parser.add_argument("--public-key", type=Path, required=True)
    args = parser.parse_args()
    try:
        verify(
            os.environ.get("WINDOWS_QA_RECEIPT", ""), os.environ.get("WINDOWS_QA_SIGNATURE", ""),
            args.public_key, {
                "candidate_run": args.run,
                "agent_revision": args.revision,
                "agent_version": args.version,
                "agent_sha256": args.sha256,
            },
        )
    except (OSError, ValueError, KeyError, TypeError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"Windows qualification verification failed: {error}\n")
    print("Verified the signed qualification receipt for the exact Windows candidate.")


if __name__ == "__main__":
    main()
