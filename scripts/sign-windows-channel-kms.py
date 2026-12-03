#!/usr/bin/env python3
"""Sign an approved Windows agent ZIP without exporting the AWS KMS private key."""

import argparse
import base64
import hashlib
import json
import re
import shutil
import subprocess
import tempfile
from pathlib import Path


ALGORITHM = "RSASSA_PKCS1_V1_5_SHA_256"


def aws_kms(region, operation, *args):
    result = subprocess.run(
        ["aws", "kms", operation, "--region", region, "--output", "json", *args],
        capture_output=True,
        check=True,
    )
    return json.loads(result.stdout)


def write_public_keys(der, directory):
    pem = subprocess.run(
        ["openssl", "pkey", "-pubin", "-inform", "DER", "-pubout"],
        input=der,
        capture_output=True,
        check=True,
    ).stdout
    (directory / "release-public-key.pem").write_bytes(pem)
    modulus_text = subprocess.run(
        ["openssl", "rsa", "-pubin", "-noout", "-modulus"],
        input=pem,
        capture_output=True,
        check=True,
    ).stdout
    description = subprocess.run(
        ["openssl", "pkey", "-pubin", "-text_pub", "-noout"],
        input=pem,
        capture_output=True,
        check=True,
    ).stdout
    modulus = re.fullmatch(rb"Modulus=([0-9A-Fa-f]+)\s*", modulus_text)
    exponent = re.search(rb"^Exponent:\s+(\d+)\b", description, re.MULTILINE)
    if not modulus or not exponent:
        raise ValueError("cannot export the KMS RSA public key in Windows XML format")
    modulus_bytes = bytes.fromhex(modulus[1].decode("ascii"))
    exponent_int = int(exponent[1])
    exponent_bytes = exponent_int.to_bytes((exponent_int.bit_length() + 7) // 8, "big")
    xml = (
        "<RSAKeyValue>"
        f"<Modulus>{base64.b64encode(modulus_bytes).decode('ascii')}</Modulus>"
        f"<Exponent>{base64.b64encode(exponent_bytes).decode('ascii')}</Exponent>"
        "</RSAKeyValue>"
    )
    (directory / "release-public-key.xml").write_text(xml, encoding="utf-8")


def prepare(args, region, expected_sha):
    args.output.mkdir()
    with tempfile.TemporaryDirectory(dir=args.output) as staging:
        directory = Path(staging)
        package = directory / args.package.name
        shutil.copyfile(args.package, package)
        digest = hashlib.sha256()
        with package.open("rb") as body:
            for chunk in iter(lambda: body.read(1024 * 1024), b""):
                digest.update(chunk)
        if digest.hexdigest() != expected_sha:
            raise ValueError("ZIP differs from the approved release candidate")
        key = aws_kms(region, "get-public-key", "--key-id", args.key_arn)
        if (key.get("KeyId") != args.key_arn or key.get("KeyUsage") != "SIGN_VERIFY"
                or ALGORITHM not in key.get("SigningAlgorithms", [])):
            raise ValueError("unexpected KMS signing key")
        der = base64.b64decode(key["PublicKey"], validate=True)
        write_public_keys(der, directory)

        manifest = directory / "manifest.json"
        manifest.write_bytes(json.dumps(
            {"version": args.version, "sha256": expected_sha, "channel": args.channel},
            separators=(",", ":"),
        ).encode("utf-8"))
        result = aws_kms(region, "sign", "--key-id", args.key_arn, "--message",
                         f"fileb://{manifest}", "--message-type", "RAW",
                         "--signing-algorithm", ALGORITHM)
        if result.get("KeyId") != args.key_arn or result.get("SigningAlgorithm") != ALGORITHM:
            raise ValueError("KMS returned an unexpected signer or algorithm")
        (directory / "manifest.sig").write_bytes(base64.b64decode(result["Signature"], validate=True))
        subprocess.run(
            ["openssl", "dgst", "-sha256", "-verify", str(directory / "release-public-key.pem"),
             "-sigopt", "rsa_padding_mode:pkcs1", "-signature", str(directory / "manifest.sig"), str(manifest)],
            capture_output=True,
            check=True,
        )
        for path in directory.iterdir():
            path.rename(args.output / path.name)
        print(f"Signed Windows agent {args.version}")
        print(f"RSA public key SHA-256 (DER): {hashlib.sha256(der).hexdigest()}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--key-arn", required=True, help="immutable ARN of the approved AWS KMS key")
    parser.add_argument("--version", required=True)
    parser.add_argument("--channel", required=True, choices=("canary", "stable"))
    parser.add_argument("--sha256", required=True, help="approved SHA-256 from candidate evidence")
    parser.add_argument("--package", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path, help="new directory for the signed bundle")
    args = parser.parse_args()
    key = re.fullmatch(r"arn:aws:kms:(us-[a-z0-9-]+):[0-9]{12}:key/[a-f0-9-]{36}", args.key_arn)
    if not key:
        parser.error("supply an AWS KMS key ARN, not an alias")
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", args.version):
        parser.error("version must be a numeric major.minor.patch version")
    sha256 = args.sha256.lower()
    if not re.fullmatch(r"[0-9a-f]{64}", sha256):
        parser.error("supply a 64-character SHA-256")
    if args.package.name != f"sysward-{args.version}-win-x64.zip":
        parser.error("ZIP filename does not match the approved Windows version")
    try:
        prepare(args, key[1], sha256)
    except subprocess.CalledProcessError as error:
        if error.stderr:
            print(error.stderr.decode("utf-8", errors="replace").strip())
        parser.exit(1, "Windows release signing or local signature verification failed\n")
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        parser.exit(1, f"Windows release signing failed: {error}\n")


if __name__ == "__main__":
    main()
