import hashlib
import json
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

from retention import DATABASE, prune_after_success


class RetentionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name).resolve()
        self.now = datetime(2026, 11, 29, 19, 30, tzinfo=timezone.utc)  # Nov 30, 01:00 IST

    def tearDown(self):
        self.temp.cleanup()

    def backup(self, days=0):
        stamp = self.now - timedelta(days=days)
        p = self.root / (DATABASE + "_" + stamp.strftime("%Y%m%dT%H%M%SZ") + ".sql.gz")
        p.write_bytes(b"synthetic retention fixture, not a SQL backup")
        p.with_name(p.name[:-7] + ".manifest.json").write_text(json.dumps({
            "producer": "coco-sql-backup-v1", "database": DATABASE,
            "filename": p.name, "verified": True, "bytes": p.stat().st_size,
            "sha256": hashlib.sha256(p.read_bytes()).hexdigest(),
        }))
        return p

    def test_seven_ist_dates_and_boundary(self):
        backups = [self.backup(n) for n in range(10)]
        removed = prune_after_success(self.root, backups[0], self.now)
        self.assertEqual(len(removed), 3)
        self.assertTrue(all(p.exists() for p in backups[:7]))
        self.assertTrue(all(not p.exists() for p in backups[7:]))

    def test_failed_or_corrupt_new_backup_never_deletes(self):
        old, new = self.backup(8), self.backup()
        new.write_bytes(b"corrupted")
        with self.assertRaises(ValueError):
            prune_after_success(self.root, new, self.now)
        self.assertTrue(old.exists())

    def test_stale_success_cannot_trigger_cleanup(self):
        old, yesterday = self.backup(8), self.backup(1)
        with self.assertRaises(ValueError):
            prune_after_success(self.root, yesterday, self.now)
        self.assertTrue(old.exists())

    def test_unknown_partial_and_unverified_files_are_untouched(self):
        new = self.backup()
        old = self.backup(8)
        old.with_name(old.name[:-7] + ".manifest.json").write_text('{"verified":false}')
        unknown = self.root / "someone-elses-backup.bak"
        unknown.write_bytes(b"keep")
        partial = self.root / "unfinished.partial"
        partial.write_bytes(b"keep")
        self.assertEqual(prune_after_success(self.root, new, self.now), [])
        self.assertTrue(all(p.exists() for p in [old, unknown, partial]))

    def test_success_must_be_inside_owned_directory(self):
        new = self.backup()
        with tempfile.TemporaryDirectory() as other:
            with self.assertRaises(ValueError):
                prune_after_success(Path(other), new, self.now)


if __name__ == "__main__":
    unittest.main()
