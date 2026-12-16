#!/usr/bin/env python3
import base64
from datetime import datetime, timedelta, timezone
import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest


SPEC = importlib.util.spec_from_file_location(
    "qualification", Path(__file__).with_name("verify-release-qualification.py")
)
QUALIFICATION = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(QUALIFICATION)


class QualificationTest(unittest.TestCase):
    def test_signature_candidate_coverage_and_freshness(self):
        now = datetime.now(timezone.utc)
        expected = {
            "candidate_run": "123",
            "agent_revision": "a" * 40,
            "agent_version": "1.2.3",
            "agent_sha256": "b" * 64,
        }
        receipt = {
            **expected,
            "schema": QUALIFICATION.SCHEMA,
            "repository": "sysward/windows-agent-source",
            "web_revision": "c" * 40,
            "web_image": "sha256:" + "d" * 64,
            "cve_image": "sha256:" + "e" * 64,
            "cases": sorted(QUALIFICATION.CASES),
            "qualified_at": now.isoformat(),
            "expires_at": (now + timedelta(hours=1)).isoformat(),
        }
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            key, public, body = (root / name for name in ("private.pem", "public.pem", "receipt.json"))
            subprocess.run(["openssl", "genpkey", "-algorithm", "ED25519", "-out", str(key)], check=True)
            subprocess.run(["openssl", "pkey", "-in", str(key), "-pubout", "-out", str(public)], check=True)

            def sign(content):
                body.write_text(json.dumps(content), encoding="utf-8")
                signature = subprocess.check_output(
                    ["openssl", "pkeyutl", "-sign", "-inkey", str(key), "-rawin", "-in", str(body)]
                )
                return base64.b64encode(body.read_bytes()).decode(), base64.b64encode(signature).decode()

            signed = sign(receipt)
            QUALIFICATION.verify(*signed, public, expected, now)
            with self.assertRaisesRegex(ValueError, "exact Windows candidate"):
                QUALIFICATION.verify(*signed, public, {**expected, "agent_sha256": "f" * 64}, now)
            with self.assertRaisesRegex(ValueError, "expired"):
                QUALIFICATION.verify(*signed, public, expected, now + timedelta(hours=2))
            with self.assertRaisesRegex(ValueError, "all five"):
                QUALIFICATION.verify(*sign({**receipt, "cases": receipt["cases"][:-1]}), public, expected, now)
            with self.assertRaises(subprocess.CalledProcessError):
                QUALIFICATION.verify(sign({**receipt, "agent_version": "9.9.9"})[0], signed[1], public, expected, now)


if __name__ == "__main__":
    unittest.main()
