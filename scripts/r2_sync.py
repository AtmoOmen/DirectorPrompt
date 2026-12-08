#!/usr/bin/env python3
"""Sync DirectorPrompt Velopack packages and manifests to Cloudflare R2."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import urllib.request
from pathlib import Path
from typing import Any

import boto3
from botocore.config import Config

MANIFEST_CACHE_CONTROL = "public, max-age=60, must-revalidate"
IMMUTABLE_CACHE_CONTROL = "public, max-age=31536000, immutable"
WIN_NUPKG_RE = re.compile(r"^DirectorPrompt-(.+)-(full|delta)\.nupkg$")
LINUX_NUPKG_RE = re.compile(r"^DirectorPrompt-(.+)-linux-(full|delta)\.nupkg$")


def require_env(name: str) -> str:
    value = os.environ.get(name, "").strip()
    if not value:
        raise RuntimeError(f"Missing required environment variable: {name}")
    return value


def create_s3_client(account_id: str, access_key: str, secret_key: str) -> Any:
    return boto3.client(
        "s3",
        endpoint_url=f"https://{account_id}.r2.cloudflarestorage.com",
        aws_access_key_id=access_key,
        aws_secret_access_key=secret_key,
        region_name="auto",
        config=Config(retries={"max_attempts": 3, "mode": "standard"}),
    )


def is_channel_nupkg(filename: str, channel: str) -> bool:
    if not re.search(r"-(full|delta)\.nupkg$", filename):
        return False
    is_linux = bool(re.search(r"-linux-(full|delta)\.nupkg$", filename))
    return is_linux if channel == "linux" else not is_linux


def purge_cache(zone_id: str, token: str, urls: list[str]) -> None:
    payload = json.dumps({"files": urls}).encode("utf-8")
    req = urllib.request.Request(
        f"https://api.cloudflare.com/client/v4/zones/{zone_id}/purge_cache",
        data=payload,
        method="POST",
        headers={
            "Authorization": f"Bearer {token}",
            "Content-Type": "application/json",
        },
    )
    with urllib.request.urlopen(req, timeout=30) as resp:
        result = json.loads(resp.read().decode("utf-8"))
    if not result.get("success"):
        raise RuntimeError(f"Cloudflare purge_cache failed: {result}")
    for url in urls:
        print(f"[purged] {url}")


def delete_stale_nupkgs(s3: Any, bucket: str, channel: str, keep_filenames: set[str]) -> None:
    stale_keys: list[str] = []
    paginator = s3.get_paginator("list_objects_v2")
    for page in paginator.paginate(Bucket=bucket):
        for obj in page.get("Contents", []):
            key = obj["Key"]
            if is_channel_nupkg(key, channel) and key not in keep_filenames:
                stale_keys.append(key)

    for i in range(0, len(stale_keys), 1000):
        batch = [{"Key": k} for k in stale_keys[i : i + 1000]]
        s3.delete_objects(Bucket=bucket, Delete={"Objects": batch})
    for k in stale_keys:
        print(f"[deleted] stale {channel} nupkg: {k}")


def upload_nupkg(s3: Any, bucket: str, path: Path) -> None:
    with path.open("rb") as f:
        s3.upload_fileobj(
            f,
            bucket,
            path.name,
            ExtraArgs={
                "ContentType": "application/octet-stream",
                "CacheControl": IMMUTABLE_CACHE_CONTROL,
            },
        )
    print(f"[uploaded] {path.name}")


def version_sort_key(version: str) -> tuple[int, ...]:
    cleaned = version.lstrip("v")
    return tuple(int(part) for part in cleaned.split(".") if part.isdigit())


def cmd_upload(args: argparse.Namespace, s3: Any, bucket: str, zone_id: str, purge_token: str, cdn_base_url: str) -> None:
    output_dir = Path(args.output_dir)
    releases_json_path = Path(args.releases_json)
    release_filename = f"releases.{args.channel}.json"

    manifest_data = json.loads(releases_json_path.read_text(encoding="utf-8-sig"))
    keep_filenames = {str(a["FileName"]) for a in manifest_data.get("Assets", [])}

    for nupkg in sorted(output_dir.glob("*.nupkg")):
        upload_nupkg(s3, bucket, nupkg)

    s3.put_object(
        Bucket=bucket,
        Key=release_filename,
        Body=releases_json_path.read_bytes(),
        ContentType="application/json; charset=utf-8",
        CacheControl=MANIFEST_CACHE_CONTROL,
    )
    print(f"[uploaded] {release_filename}")

    delete_stale_nupkgs(s3, bucket, args.channel, keep_filenames)
    purge_cache(zone_id, purge_token, [f"{cdn_base_url}/{release_filename}"])


def cmd_backfill(args: argparse.Namespace, s3: Any, bucket: str, zone_id: str, purge_token: str, cdn_base_url: str) -> None:
    repo = require_env("GITHUB_REPOSITORY")
    require_env("GH_TOKEN")
    release_filename = f"releases.{args.channel}.json"
    name_re = LINUX_NUPKG_RE if args.channel == "linux" else WIN_NUPKG_RE

    raw_tags = subprocess.check_output(
        ["gh", "release", "list", "--repo", repo, "--limit", str(args.limit), "--json", "tagName", "--jq", ".[].tagName"],
        text=True,
        encoding="utf-8",
    )
    tags = [line.strip() for line in raw_tags.splitlines() if line.strip()]
    if not tags:
        raise RuntimeError("No GitHub releases found.")

    all_assets: list[dict[str, Any]] = []
    with tempfile.TemporaryDirectory(prefix=f"dp_backfill_{args.channel}_") as tmp:
        work_dir = Path(tmp)
        for tag in tags:
            print(f"[backfill] processing {tag}")
            proc = subprocess.run(
                ["gh", "release", "download", tag, "--repo", repo, "--pattern", "*.nupkg", "--dir", str(work_dir), "--clobber"],
                capture_output=True,
                text=True,
            )
            if proc.returncode != 0:
                print(f"[warn] download of {tag} failed (exit={proc.returncode}), skipping")
                continue

            for nupkg in sorted(work_dir.glob("*.nupkg")):
                if not is_channel_nupkg(nupkg.name, args.channel):
                    nupkg.unlink()
                    continue
                m = name_re.match(nupkg.name)
                if not m:
                    print(f"[warn] cannot parse filename: {nupkg.name}, skipping")
                    nupkg.unlink()
                    continue

                version = m.group(1)
                pkg_type = "Full" if m.group(2) == "full" else "Delta"
                data = nupkg.read_bytes()
                sha1 = hashlib.sha1(data).hexdigest().upper()
                sha256 = hashlib.sha256(data).hexdigest().upper()
                size = len(data)

                all_assets.append(
                    {
                        "PackageId": args.pack_id,
                        "Version": version,
                        "Type": pkg_type,
                        "FileName": nupkg.name,
                        "SHA1": sha1,
                        "SHA256": sha256,
                        "Size": size,
                    }
                )
                upload_nupkg(s3, bucket, nupkg)
                nupkg.unlink()

    if not all_assets:
        raise RuntimeError(f"No {args.channel} nupkg assets found in latest {args.limit} releases.")

    sorted_assets = sorted(all_assets, key=lambda a: version_sort_key(a["Version"]), reverse=True)
    releases_json_bytes = (json.dumps({"Assets": sorted_assets}, indent=2, ensure_ascii=False) + "\n").encode("utf-8")

    s3.put_object(
        Bucket=bucket,
        Key=release_filename,
        Body=releases_json_bytes,
        ContentType="application/json; charset=utf-8",
        CacheControl=MANIFEST_CACHE_CONTROL,
    )
    print(f"[uploaded] {release_filename}")

    keep_filenames = {a["FileName"] for a in sorted_assets}
    delete_stale_nupkgs(s3, bucket, args.channel, keep_filenames)
    purge_cache(zone_id, purge_token, [f"{cdn_base_url}/{release_filename}"])


def main() -> int:
    parser = argparse.ArgumentParser(description="Sync DirectorPrompt release assets to R2")
    sub = parser.add_subparsers(dest="command", required=True)

    p_upload = sub.add_parser("upload", help="Upload built nupkgs and channel manifest to R2")
    p_upload.add_argument("--channel", choices=["win", "linux"], required=True)
    p_upload.add_argument("--output-dir", required=True, help="Directory containing built *.nupkg")
    p_upload.add_argument("--releases-json", required=True, help="Path to merged releases.<channel>.json")

    p_backfill = sub.add_parser("backfill", help="Backfill recent GitHub releases to R2")
    p_backfill.add_argument("--channel", choices=["win", "linux"], required=True)
    p_backfill.add_argument("--limit", type=int, default=10, help="Number of recent releases to backfill")
    p_backfill.add_argument("--pack-id", default="DirectorPrompt", help="Velopack PackageId")

    args = parser.parse_args()

    account_id = require_env("R2_ACCOUNT_ID")
    access_key = require_env("R2_ACCESS_KEY_ID")
    secret_key = require_env("R2_SECRET_ACCESS_KEY")
    zone_id = require_env("CF_ZONE_ID")
    purge_token = require_env("CF_PURGE_API_TOKEN")
    bucket = os.environ.get("R2_BUCKET_NAME", "directorprompt-distribute").strip()
    cdn_base_url = os.environ.get("CDN_BASE_URL", "https://dp-distribute.atmoomen.top").strip().rstrip("/")

    s3 = create_s3_client(account_id, access_key, secret_key)
    if args.command == "upload":
        cmd_upload(args, s3, bucket, zone_id, purge_token, cdn_base_url)
    elif args.command == "backfill":
        cmd_backfill(args, s3, bucket, zone_id, purge_token, cdn_base_url)

    return 0


if __name__ == "__main__":
    sys.exit(main())
