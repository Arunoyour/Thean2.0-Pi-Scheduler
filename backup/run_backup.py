"""Run an isolated, read-only logical SQL export. Never log source credentials."""
import fcntl
import gzip
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from datetime import datetime, timezone

from retention import DATABASE, prune_after_success

ROOT = Path('/var/backups/coco-sql')
CONFIG = Path('/etc/coco-sql-backup/source.json')
IMAGE = 'coco-sql-backup:1'


def main():
    os.umask(0o077)
    ROOT.mkdir(mode=0o700, parents=True, exist_ok=True)
    if ROOT.is_symlink() or ROOT.resolve() != ROOT:
        raise RuntimeError('Unsafe backup directory')
    with (ROOT / '.backup.lock').open('w') as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RuntimeError('Another backup is already running')
        container = 'coco-sql-backup-job'
        work = Path(tempfile.mkdtemp(prefix='.inflight-', dir=ROOT))
        try:
            if shutil.disk_usage(ROOT).free < 2 * 1024**3:
                raise RuntimeError('Less than 2 GiB free disk space; keeping existing backups')
            subprocess.run([
                'docker', 'run', '--rm', '--name', container,
                '--memory', '768m', '--cpus', '0.75', '--pids-limit', '128',
                '--read-only', '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges',
                '--tmpfs', '/tmp:rw,noexec,nosuid,size=128m',
                '-v', str(CONFIG)+':/run/secrets/source.json:ro',
                '-v', str(work)+':/output', IMAGE,
                '--export-only', '/run/secrets/source.json', '/output',
            ], check=True, timeout=3300)
            manifests = list(work.glob('*.manifest.json'))
            if len(manifests) != 1:
                raise RuntimeError('Exporter did not produce one validated manifest')
            metadata = json.loads(manifests[0].read_text())
            filename = metadata['filename']
            if Path(filename).name != filename or not filename.startswith(DATABASE+'_') or not filename.endswith('.sql.gz'):
                raise RuntimeError('Unexpected archive name')
            archive = work / filename
            if metadata.get('verified') is not True or metadata.get('database') != DATABASE:
                raise RuntimeError('Export validation failed')
            with archive.open('rb') as stream:
                digest = hashlib.file_digest(stream, 'sha256').hexdigest()
            if digest != metadata['sha256'] or archive.stat().st_size != metadata['bytes']:
                raise RuntimeError('Archive checksum/size mismatch')
            with gzip.open(archive, 'rb') as stream:
                while stream.read(1024 * 1024):
                    pass
            target = ROOT / filename
            target_manifest = ROOT / manifests[0].name
            if target.exists() or target_manifest.exists():
                raise RuntimeError('Refusing to replace an existing backup')
            archive.chmod(0o600)
            manifests[0].chmod(0o600)
            for file in (archive, manifests[0]):
                with file.open('rb') as stream:
                    os.fsync(stream.fileno())
            archive.rename(target)
            manifests[0].rename(target_manifest)
            directory_fd = os.open(ROOT, os.O_RDONLY | os.O_DIRECTORY)
            try:
                os.fsync(directory_fd)
            finally:
                os.close(directory_fd)
            removed = prune_after_success(ROOT, target, datetime.now(timezone.utc))
            status = {'status': 'success', 'filename': filename, 'bytes': metadata['bytes'],
                      'sha256': digest, 'tables': metadata['table_count'], 'rows': metadata['total_rows'],
                      'completed_at_utc': datetime.now(timezone.utc).isoformat(),
                      'verification': metadata['verification'], 'removed': removed}
            (ROOT / 'last-success.json.tmp').write_text(json.dumps(status, indent=2))
            (ROOT / 'last-success.json.tmp').replace(ROOT / 'last-success.json')
            print(json.dumps(status), flush=True)
        finally:
            subprocess.run(['docker', 'rm', '-f', container], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
            # Only remove the exact private temporary directory created by this run.
            if work.parent == ROOT and work.name.startswith('.inflight-') and not work.is_symlink():
                shutil.rmtree(work)


if __name__ == '__main__':
    main()
