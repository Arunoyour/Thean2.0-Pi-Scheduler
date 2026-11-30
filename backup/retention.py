"""Retention for validated CoCo SQL script archives. Call only after backup verification."""
import hashlib
import json
import re
from datetime import datetime, timedelta, timezone
from pathlib import Path

DATABASE = "databas1_CoCocabs"
IST = timezone(timedelta(hours=5, minutes=30))
NAME = re.compile(r"databas1_CoCocabs_(\d{8}T\d{6}Z)\.sql\.gz")


def _metadata(directory: Path, backup: Path):
    if backup.parent != directory or backup.is_symlink() or not backup.is_file():
        raise ValueError("Backup must be a regular file inside the backup directory")
    match = NAME.fullmatch(backup.name)
    if not match:
        raise ValueError("Unexpected backup filename")
    stamp = datetime.strptime(match[1], "%Y%m%dT%H%M%SZ").replace(tzinfo=timezone.utc)
    manifest = backup.with_name(backup.name[:-7] + ".manifest.json")
    if manifest.is_symlink() or not manifest.is_file():
        raise ValueError("Verified backup manifest is missing")
    data = json.loads(manifest.read_text(encoding="utf-8"))
    if (data.get("producer") != "coco-sql-backup-v1" or data.get("database") != DATABASE
            or data.get("filename") != backup.name or data.get("verified") is not True
            or data.get("bytes") != backup.stat().st_size or backup.stat().st_size == 0):
        raise ValueError("Backup manifest does not describe a verified CoCo backup")
    return stamp, manifest, data


def prune_after_success(directory: Path, successful_backup: Path, now: datetime):
    """Keep today plus six previous IST dates. Never prune after a failed backup.

    The producer must validate the complete archive and its export fingerprints
    before writing the manifest. This helper cannot establish SQL restorability.
    """
    if now.tzinfo is None:
        raise ValueError("An explicit timezone is required")
    directory = Path(directory).absolute()
    if directory.is_symlink() or directory.resolve(strict=True) != directory:
        raise ValueError("Backup directory must not traverse symlinks")
    successful_backup = Path(successful_backup).absolute()
    stamp, _, data = _metadata(directory, successful_backup)
    if stamp.astimezone(IST).date() != now.astimezone(IST).date() or stamp > now:
        raise ValueError("A successful backup from today is required before retention")
    digest = hashlib.sha256()
    with successful_backup.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    if digest.hexdigest() != data.get("sha256"):
        raise ValueError("The new backup checksum does not match")
    cutoff = now.astimezone(IST).date() - timedelta(days=6)
    removed = []
    for candidate in sorted(directory.glob("databas1_CoCocabs_*.sql.gz")):
        try:
            old_stamp, manifest, _ = _metadata(directory, candidate)
        except (ValueError, OSError, KeyError):
            continue  # Unknown, partial or externally managed files are untouched.
        if old_stamp.astimezone(IST).date() < cutoff:
            candidate.unlink()
            manifest.unlink()
            removed.append(candidate.name)
    return removed
