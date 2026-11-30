# CoCo SQL script backups

Runs separately from the trip scheduler, daily at **01:00 Asia/Kolkata**. The user authorized online best-effort exports on 29 November 2026. Snapshot isolation is disabled at the SQL host; separate table reads do not represent a single transaction-wide point in time.

## Deployment

Publish `exporter/SqlScriptBackup.csproj` into a `publish` directory alongside `backup/Dockerfile`. Build the image as `coco-sql-backup:1`. Install the Python scripts under `/opt/coco-sql-backup`, units under `/etc/systemd/system`, and a root-only JSON connection file under `/etc/coco-sql-backup/source.json` with `server`, `database`, `username`, `password`. This private file is mounted read-only at runtime and must never enter the image or Git.

The service creates `.sql.gz` application schema-and-data archives and matching `.manifest.json` evidence in `/var/backups/coco-sql` (directory mode 0700, files 0600). It uses a read-only SQL connection, overlap lock, 55-minute export timeout, 768 MiB container memory limit, and a 2 GiB free-space floor. Existing trip-scheduler services are independent.

Before publishing an archive, the exporter reads it back, checks per-table INSERT counts and exact data fingerprints, and checks that the object/index inventory did not change during export. The wrapper verifies gzip integrity, size and SHA-256, and flushes files before retention. This is **archive validation, not a nightly database restore test**. A separately generated logical export was fully restored locally: 175 tables, 324,812 rows and 1,601 inventory entries matched.

Schema names on legacy module definitions are explicitly qualified. Microsoft's SQL ScriptDom parser derives function/table/view dependencies from definitions even when catalog dependency rows are hidden from the SQL login. Foreign keys and triggers follow data. Unknown statement shapes, parser errors and unresolved dependency cycles fail closed. Such failures require investigation rather than publishing an unverified file.

## Retention and operations

Keep today and the previous six IST calendar dates. Prune only recognized job-owned archive/manifest pairs after a fresh successful archive with matching checksum; failed exports do not delete existing backups. Unknown files, partial files, symlinks and the manual-tests directory are untouched. Private temporary work from a completed/failed process is removed; after a hard server crash, inspect leftover `.inflight-*` directories before removing them.

- Enable: `systemctl enable --now coco-sql-backup.timer`
- Manual run: `systemctl start coco-sql-backup.service`
- Schedule: `systemctl list-timers coco-sql-backup.timer`
- Logs/failures: `journalctl -u coco-sql-backup.service`
- Latest successful run: `/var/backups/coco-sql/last-success.json`
- Disable: `systemctl disable --now coco-sql-backup.timer`

A persistent timer catches a missed run after downtime; overlapping starts are prevented. Failures are recorded in systemd/journal; no external notification integration is configured.

## Restore limits

Restore into an **empty separate database** using a SQL client that understands GO batch separators, with the collation recorded in the manifest. Verify the archive SHA-256 before use. Never execute against the live source as a restore test. Server logins/jobs, credentials and original rowversion values are outside this application logical export. A successful restore cannot prove cross-table business consistency during concurrent source writes. Provider-managed native/snapshot backups would improve recovery guarantees.

Run `python -m unittest discover -s backup -p 'test_*.py' -v` and the exporter `--self-test`. No credentials or exported data belong in this repository.
