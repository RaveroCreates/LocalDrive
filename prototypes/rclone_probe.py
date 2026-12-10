"""THROWAWAY local-backend WinFsp comparison. Never accesses provider credentials.
Uses an EXISTING installed engine; records its hash, does not claim release provenance.
Creates one temporary mount with owner/SYSTEM ACL, private config/cache/backing store.
Run: python prototypes/rclone_probe.py --output docs/research/results/rclone-local.json
"""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import sys
from fs_probe import K32, allocated, run


def wait_for(predicate, seconds):
    deadline = time.monotonic()+seconds
    while time.monotonic() < deadline:
        if predicate(): return
        time.sleep(.2)
    raise TimeoutError('scratch mount condition did not complete')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--engine', type=Path, default=Path(os.environ['LOCALAPPDATA'])/'Programs/LocalDrive/Engine/tools/rclone/rclone.exe')
    args = parser.parse_args()
    if os.name != 'nt' or sys.flags.optimize: parser.error('Windows without -O required')
    engine = args.engine.resolve(strict=True)
    env = {k:v for k,v in os.environ.items() if not k.upper().startswith('RCLONE_')}
    version = subprocess.check_output([str(engine), 'version'], env=env, text=True, timeout=15)
    sid = subprocess.check_output(['powershell', '-NoProfile', '-Command',
        '[Security.Principal.WindowsIdentity]::GetCurrent().User.Value'], text=True, timeout=15).strip()
    if not sid.startswith('S-1-'): raise ValueError('invalid local SID')
    used = K32.GetLogicalDrives()
    drive = next((chr(i+65)+':' for i in range(25,17,-1) if not used & (1 << i)), None)
    if drive is None: raise RuntimeError('no unused scratch drive letter')
    mount = Path(drive+'/')
    with socket.socket() as s:
        s.bind(('127.0.0.1',0)); port = s.getsockname()[1]
    password = secrets.token_hex(24)
    env['RCLONE_RC_USER'] = 'localdrive-probe'; env['RCLONE_RC_PASS'] = password
    auth = 'Basic '+base64.b64encode(('localdrive-probe:'+password).encode()).decode()
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    def rc(method, authenticated=True):
        headers = {'Content-Type':'application/json'}
        if authenticated: headers['Authorization'] = auth
        request = urllib.request.Request(f'http://127.0.0.1:{port}/{method}', data=b'{}', headers=headers)
        with opener.open(request, timeout=5) as response: return json.load(response)

    report = {'prototype':'rclone-winfsp-local-backend', 'utc':time.strftime('%Y-%m-%dT%H:%M:%SZ',time.gmtime()),
              'engine_sha256':hashlib.sha256(engine.read_bytes()).hexdigest(), 'engine_version':version,
              'provenance':'Existing installed engine, not independently matched to a released archive.',
              'excluded':['TeraBox','Steam','gameplay','exact V1 binary comparison','power loss']}
    scratch_parent = Path(__file__).resolve().parents[1]/'.pi/research-cache'
    scratch_parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='LocalDrive-THROWAWAY-mount-',dir=scratch_parent) as temp:
        root = Path(temp); backing = root/'backing'; cache = root/'cache'
        backing.mkdir(); cache.mkdir(); config = root/'empty.conf'; config.write_text('')
        command = [str(engine), 'mount', ':local:'+str(backing), drive,
            '--config', str(config), '--cache-dir', str(cache), '--vfs-cache-mode','full',
            '--vfs-cache-max-size','8M','--vfs-cache-poll-interval','1s',
            '--vfs-write-back','2s','--buffer-size','0', '--dir-cache-time','2m',
            '--file-perms','0770','--dir-perms','0770','--option','AddWriteEaAccess',
            '--option',f'FileSecurity=D:P(A;;FA;;;{sid})(A;;FA;;;SY)',
            '--rc','--rc-addr',f'127.0.0.1:{port}','--log-level','ERROR']
        process = None
        with (root/'engine.log').open('w') as log:
            try:
                process = subprocess.Popen(command, env=env, stdout=log, stderr=log)
                def ready():
                    if process.poll() is not None: raise RuntimeError('scratch engine exited before mounting')
                    try: return mount.is_dir() and bool(rc('core/version'))
                    except (OSError, urllib.error.URLError): return False
                wait_for(ready,30)
                try:
                    rc('core/version', authenticated=False)
                    report['unauthorized_rc_http_status'] = 'unexpected-success'
                except urllib.error.HTTPError as error:
                    report['unauthorized_rc_http_status'] = error.code
                with tempfile.TemporaryDirectory(prefix='LocalDrive-THROWAWAY-',dir=mount) as testdir:
                    report['results'] = run(Path(testdir), large_sparse=False)
                held = mount/'held-cache-test'
                with held.open('w+b',buffering=0) as f:
                    block = secrets.token_bytes(1024**2)
                    for _ in range(16): assert f.write(block) == len(block)
                    os.fsync(f.fileno())
                    time.sleep(3)  # Three configured eviction intervals with the file still open.
                    physical = sum(allocated(p) for p in cache.rglob('*') if p.is_file())
                    report['held_open_cache'] = {'target_bytes':8*1024**2,
                        'written_payload_bytes':16*1024**2, 'observed_cache_file_allocation_bytes':physical,
                        'exceeded_target':physical>8*1024**2,
                        'note':'Point sample, not peak; excludes NTFS metadata and backing store.'}
                wait_for(lambda:(backing/'held-cache-test').exists() and
                    (backing/'held-cache-test').stat().st_size==16*1024**2,30)
                with (backing/'held-cache-test').open('rb') as f:
                    assert f.read() == block*16
                report['local_backend_upload_readback'] = 'pass'
                held.unlink()
                # Explicitly check empty-file persistence, not just visibility in VFS cache.
                empty = mount/'empty-persist'; empty.touch()
                wait_for(lambda:(backing/'empty-persist').exists(),15)
                assert (backing/'empty-persist').stat().st_size == 0
                report['local_backend_zero_byte_persistence'] = 'pass'
                empty.unlink()
            except Exception as error:
                report['fatal_error'] = {'type':type(error).__name__, 'message':str(error).replace(str(root),'<scratch>')}
            finally:
                if process is not None and process.poll() is None:
                    try: rc('core/quit'); process.wait(timeout=15)
                    except (OSError, ValueError, subprocess.TimeoutExpired):
                        process.terminate(); process.wait(timeout=10)
                wait_for(lambda:not mount.exists(),15)
                report['owned_mount_removed'] = True
    report['scratch_removed'] = True
    args.output.parent.mkdir(parents=True,exist_ok=True)
    args.output.write_text(json.dumps(report,indent=2)+'\n',encoding='utf-8')
    print(json.dumps(report,indent=2))
    return int('fatal_error' in report or report.get('unauthorized_rc_http_status') != 401 or
               any(x['status']=='fail' for x in report.get('results',[])))

if __name__ == '__main__': sys.exit(main())
