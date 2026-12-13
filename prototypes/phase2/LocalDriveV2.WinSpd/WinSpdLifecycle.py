"""Lifecycle-only controller for an enrolled disposable Windows/WinSpd NTFS checkpoint."""
import argparse
from contextlib import contextmanager
import csv
import ctypes as c
from ctypes import wintypes as w
import json
import os
from pathlib import Path
import re
import struct
import subprocess as sp
import sys
import time
import uuid


def event(stage, **fields):
    print(json.dumps(dict(stage=stage, seconds=time.monotonic(), **fields)), flush=True)


def api(name, result, *args):
    fn = getattr(kernel, name)
    fn.restype, fn.argtypes = result, args
    return fn


kernel = c.WinDLL('kernel32', use_last_error=True)
ptr = c.c_void_p
create = api('CreateFileW', w.HANDLE, w.LPCWSTR, w.DWORD, w.DWORD, ptr, w.DWORD, w.DWORD, w.HANDLE)
ctl = api('DeviceIoControl', w.BOOL, w.HANDLE, w.DWORD, ptr, w.DWORD, ptr, w.DWORD, c.POINTER(w.DWORD), ptr)
close = api('CloseHandle', w.BOOL, w.HANDLE)
flush = api('FlushFileBuffers', w.BOOL, w.HANDLE)
volume_info = api('GetVolumeInformationW', w.BOOL, w.LPCWSTR, w.LPWSTR, w.DWORD, ptr, ptr, ptr, w.LPWSTR, w.DWORD)
first_volume = api('FindFirstVolumeW', w.HANDLE, w.LPWSTR, w.DWORD)
next_volume = api('FindNextVolumeW', w.BOOL, w.HANDLE, w.LPWSTR, w.DWORD)
close_enum = api('FindVolumeClose', w.BOOL, w.HANDLE)
letter_volume = api('GetVolumeNameForVolumeMountPointW', w.BOOL, w.LPCWSTR, w.LPWSTR, w.DWORD)
assign_letter = api('SetVolumeMountPointW', w.BOOL, w.LPCWSTR, w.LPCWSTR)
get_letters = api('GetLogicalDrives', w.DWORD)
boot_ticks = api('GetTickCount64', c.c_ulonglong)
open_process = api('OpenProcess', w.HANDLE, w.DWORD, w.BOOL, w.DWORD)
terminate = api('TerminateProcess', w.BOOL, w.HANDLE, w.UINT)
wait_process = api('WaitForSingleObject', w.DWORD, w.HANDLE, w.DWORD)
local_free = api('LocalFree', ptr, ptr)
INVALID = c.c_void_p(-1).value
DISK_INTERFACE = '{53f56307-b6bf-11d0-94f2-00a0c91efb8b}'
GPT_BASIC = uuid.UUID('ebd0a0a2-b9e5-4433-87c0-68b6b72699c7').bytes_le
WINDOWS = Path(os.environ['SystemRoot']) / 'System32'


@contextmanager
def device(path, access=0, share=7):
    h = create(path, access, share, None, 3, 0, None)
    if h == INVALID:
        raise c.WinError(c.get_last_error())
    try:
        yield h
    finally:
        close(h)


def ioctl(h, code, data=b'', size=16384):
    result, count = c.create_string_buffer(size), w.DWORD()
    if not ctl(h, code, data or None, len(data), result if size else None, size, c.byref(count), None):
        raise c.WinError(c.get_last_error())
    return result.raw[:count.value]


def disks(product):
    text = sp.check_output([str(WINDOWS/'pnputil.exe'), '/enum-interfaces', '/enabled', '/class', DISK_INTERFACE],
                           timeout=5, errors='replace')
    pattern = rf'\\\\\?\\SCSI#Disk&Ven_WinSpd&Prod_{re.escape(product)}#[^\s#]+#{re.escape(DISK_INTERFACE)}'
    return list(dict.fromkeys(re.findall(pattern, text, re.I)))


def inventory(cfg):
    result = sp.check_output([str(WINDOWS/'tasklist.exe'), '/fo', 'csv', '/nh'], timeout=8, errors='replace')
    candidates = [{'image': row[0], 'pid': int(row[1])} for row in csv.reader(result.splitlines())
                  if len(row) >= 2 and row[1].isdigit() and (row[0].casefold() == 'dotnet.exe'
                  or row[0].casefold().startswith(('localdrive', 'terabox-helper')))]
    service = sp.check_output([str(WINDOWS/'sc.exe'), 'query', 'WinSpd'], timeout=8, errors='replace')
    state = re.search(r'\bSTATE\s*:\s*(\d+)', service)
    event('machine', uptime_ms=boot_ticks(), winspd_state=int(state[1]) if state else None,
          candidate_processes=candidates, owned_interfaces=disks(cfg.product))


def disk_identity(h, volume, product, logical):
    raw = ioctl(h, 0x2d1400, struct.pack('<III', 2, 0, 0))  # StorageDeviceIdProperty
    _, size, count = struct.unpack_from('<III', raw)
    off, matches = 12, 0
    expected = b'WinSpd  ' + product.encode().ljust(16) + b'0.1 ' + str(volume).encode()
    for i in range(count):
        if off + 16 > min(size, len(raw)):
            raise ValueError('Truncated storage identity')
        encoding, kind, length, step, association = struct.unpack_from('<IIHHI', raw, off)
        if off + 16 + length > min(size, len(raw)):
            raise ValueError('Truncated storage ID value')
        payload = raw[off+16:off+16+length]
        matches += (encoding, kind, association) == (2, 1, 0) and payload == expected
        if i + 1 < count and step < 16 + length:
            raise ValueError('Invalid storage ID offset')
        off += step
    if matches != 1:
        raise ValueError('Full WinSpd VPD ID did not match')
    kind, number, _ = struct.unpack('<III', ioctl(h, 0x2d1080))
    geometry = ioctl(h, 0x700a0)
    if kind != 7 or struct.unpack_from('<IQ', geometry, 20) != (4096, logical):
        raise ValueError('Disk geometry did not match')
    attributes, = struct.unpack_from('<Q', ioctl(h, 0x700f0), 8)
    if attributes & 1:
        raise RuntimeError('Owned disk is present but offline')
    if attributes & 2:
        raise RuntimeError('Owned disk is present but read-only')
    ioctl(h, 0x70024)  # IOCTL_DISK_IS_WRITABLE (no write)
    layout = ioctl(h, 0x70050)
    style, count = struct.unpack_from('<II', layout)
    if style != 1 or 48 + count*144 > len(layout):
        raise RuntimeError('Owned disk has no recognized GPT layout')
    parts = [(uuid.UUID(bytes_le=layout[i+48:i+64]), *struct.unpack_from('<QQ', layout, i+8))
             for i in range(48, 48+count*144, 144) if layout[i+32:i+48] == GPT_BASIC]
    if len(parts) != 1 or not all(parts[0]):
        raise RuntimeError('Expected exactly one GPT basic data partition')
    return (number, *parts[0])


def volumes():
    name = c.create_unicode_buffer(1024)
    handle = first_volume(name, len(name))
    if handle == INVALID:
        raise c.WinError(c.get_last_error())
    try:
        while True:
            yield name.value
            if not next_volume(handle, name, len(name)):
                if c.get_last_error() != 18:
                    raise c.WinError(c.get_last_error())
                break
    finally:
        close_enum(handle)


def extent(h):
    raw = ioctl(h, 0x560000)  # IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS
    if len(raw) >= 32 and struct.unpack_from('<I', raw)[0] == 1:
        return struct.unpack_from('<I4xQQ', raw, 8)
    return None


def letters_for(name):
    buf = c.create_unicode_buffer(1024)
    return [f'{chr(65+i)}:\\' for i in range(26) if get_letters() & (1 << i)
            and letter_volume(f'{chr(65+i)}:\\', buf, len(buf)) and buf.value.casefold() == name.casefold()]


def find_volume(identity):
    number, _, offset, length = identity
    matches = []
    for name in volumes():
        try:
            with device(name.rstrip('\\')) as h:
                same = extent(h) == (number, offset, length)
        except OSError:
            continue
        if same:
            matches.append(name)
    if len(matches) != 1:
        raise RuntimeError(f'Expected one volume on the exact GPT extent; found {len(matches)}')
    return matches[0]


def mount_info(cfg, allow_assign=False):
    paths = disks(cfg.product)
    if len(paths) != 1:
        raise RuntimeError(f'PnP owned interfaces: {len(paths)}')
    with device(paths[0]) as disk:
        identity = disk_identity(disk, cfg.volume, cfg.product, cfg.logical)
        if cfg.partition is not None and identity[1] != cfg.partition:
            raise ValueError('GPT partition GUID does not match the enrolled image')
        name = find_volume(identity)
        fs = c.create_unicode_buffer(64)
        if not volume_info(name, None, 0, None, None, None, fs, len(fs)):
            raise c.WinError(c.get_last_error())
        if fs.value != 'NTFS':
            raise RuntimeError(f'Owned partition filesystem: {fs.value!r}, not NTFS')
        letters = letters_for(name)
        if not letters and allow_assign:
            if disk_identity(disk, cfg.volume, cfg.product, cfg.logical) != identity or find_volume(identity) != name:
                raise ValueError('Volume identity changed before letter assignment')
            letter = next((f'{chr(65+i)}:\\' for i in range(25, 2, -1) if not get_letters() & (1 << i)), None)
            if letter is None:
                raise RuntimeError('No free drive letter')
            if not assign_letter(letter, name):
                raise c.WinError(c.get_last_error())
            letters = letters_for(name)
        if len(letters) != 1 or letters[0][:2].casefold() == os.environ['SystemDrive'].casefold():
            raise ValueError('Expected one non-system drive letter for the owned volume')
        # Read one directory entry; do not create a file or run a write workload.
        with os.scandir(letters[0]) as entries:
            next(entries, None)
        return dict(path=paths[0], disk=identity[0], partition=str(identity[1]), offset=identity[2],
                    length=identity[3], volume=name, letter=letters[0], filesystem=fs.value, writable=True)


def wait_ready(cfg, present, child=None):
    deadline = time.monotonic() + cfg.deadline
    last = None
    while time.monotonic() < deadline:
        if present and child is not None and child.poll() is not None:
            raise RuntimeError(f'WinSpd host exited {child.returncode}; see host stderr')
        try:
            if present:
                result = sp.run([sys.executable, __file__, 'probe', str(cfg.volume), str(cfg.logical),
                                 '--partition', str(cfg.partition), '--assign'], capture_output=True, text=True,
                                timeout=min(15, max(0.1, deadline-time.monotonic())))
                if result.returncode == 0:
                    return json.loads(result.stdout.strip().splitlines()[-1])['mount']
                if result.returncode == 2:
                    raise ValueError(result.stdout.strip())
                detail = result.stdout.strip() or result.stderr.strip()
            else:
                if not disks(cfg.product):
                    return
                detail = 'PnP interface still present'
        except sp.TimeoutExpired:
            detail = 'Native readiness sample timed out'
        if detail != last:
            event('waiting', present=present, detail=detail)
            last = detail
        time.sleep(1)
    raise TimeoutError(f'Readiness deadline: {last}')


def log_volume_holders(cfg, mount):
    if cfg.handle_tool is None:
        return
    buf = c.create_unicode_buffer(1024)
    dos = api('QueryDosDeviceW', w.DWORD, w.LPCWSTR, w.LPWSTR, w.DWORD)
    if not dos(mount['letter'][:2], buf, len(buf)):
        event('handle-scan-unavailable', win32=c.get_last_error())
        return
    target = buf.value
    if not re.fullmatch(r'\\Device\\HarddiskVolume\d+', target, re.I):
        event('handle-scan-unavailable', reason='Unexpected NT volume name')
        return
    try:
        for label, query in [('native', target), ('letter', mount['letter'])]:
            result = sp.run([str(cfg.handle_tool), '-accepteula', '-nobanner', query], capture_output=True,
                            text=True, errors='replace', timeout=10)
            holders = set()
            for line in result.stdout.splitlines():
                match = re.search(r'^(.*?)\s+pid:\s*(\d+).*?'+re.escape(query)+(r'(?=\\|\s|$)' if label == 'native' else ''), line, re.I)
                if match:
                    holders.add((match[1].strip(), int(match[2])))
            event('handle-scan', namespace=label, exit=result.returncode,
                  holders=[dict(image=image, pid=pid, shutdown_process=pid == os.getpid()) for image, pid in sorted(holders)],
                  no_match_reported='No matching handles found' in result.stdout)
    except (OSError, sp.SubprocessError) as exc:
        event('handle-scan-unavailable', reason=type(exc).__name__)


def stop(cfg, mount, shutdown):
    path, letter, name = mount['path'], mount['letter'], mount['volume']
    device_name = '\\\\.\\' + letter[:2]
    def check_disk():
        if disks(cfg.product) != [path]:
            raise ValueError('Owned disk interface changed before dismount')
        with device(path) as disk:
            number, part, offset, length = disk_identity(disk, cfg.volume, cfg.product, cfg.logical)
        if str(part) != mount['partition'] or (number, offset, length) != (mount['disk'], mount['offset'], mount['length']):
            raise ValueError('Owned GPT extent changed before dismount')
        return number, offset, length

    with device(device_name, 0xc0000000, 3) as vol:
        def check():
            if extent(vol) != check_disk() or letter not in letters_for(name):
                raise ValueError('Owned volume handle changed before dismount')
        check()
        event('pre-lock-flush', volume=name)
        if not flush(vol):
            raise c.WinError(c.get_last_error())
        event('lock-volume', volume=name, access='GENERIC_READ|GENERIC_WRITE', share='READ|WRITE',
              elevated=bool(c.windll.shell32.IsUserAnAdmin()))
        lock_end = time.monotonic()+45
        while True:
            try:
                ioctl(vol, 0x90018, size=0)  # FSCTL_LOCK_VOLUME
                break
            except OSError as exc:
                if exc.winerror not in (5, 32) or time.monotonic() >= lock_end:
                    check()
                    log_volume_holders(cfg, mount)
                    raise
                time.sleep(0.5)
        check()
        event('flush-volume', volume=name)
        if not flush(vol):
            raise c.WinError(c.get_last_error())
        event('dismount-volume', volume=name)
        ioctl(vol, 0x90020, size=0)  # FSCTL_DISMOUNT_VOLUME
        shutdown()
    wait_ready(cfg, False)
    if letters_for(mount['volume']):
        raise RuntimeError('Owned disk disappeared but its old volume still has a drive letter')
    event('gone', volume=mount['volume'], prior_letter=mount['letter'])


def host_args(cfg, session, receipt, mode):
    return [str(cfg.dotnet), str(cfg.host), mode, session['cache'], str(cfg.volume), str(cfg.logical),
            str(session['budget']), session['pipe'], receipt['Sha256'], str(receipt['Length']), str(session['pid'])]


def detach_legacy(cfg, session, receipt):
    # The old harness lost its stdin on exit. Pin its process handle and verify every argument.
    h = open_process(0x100001 | 0x1000, False, cfg.legacy_pid)
    if not h:
        raise c.WinError(c.get_last_error())
    try:
        query = c.WinDLL('ntdll').NtQueryInformationProcess
        query.argtypes = [w.HANDLE, w.ULONG, ptr, w.ULONG, c.POINTER(w.ULONG)]
        buf, needed = c.create_string_buffer(65536), w.ULONG()
        status = query(h, 60, buf, len(buf), c.byref(needed))
        if status:
            raise RuntimeError(f'Cannot verify old host command line: NTSTATUS {status & 0xffffffff:#010x}')
        class Unicode(c.Structure):
            _fields_ = [('length', w.USHORT), ('maximum', w.USHORT), ('buffer', ptr)]
        value = Unicode.from_buffer(buf)
        if not c.addressof(buf) <= value.buffer <= c.addressof(buf)+len(buf)-value.length:
            raise ValueError('Invalid command line buffer')
        argc = c.c_int()
        split = c.windll.shell32.CommandLineToArgvW
        split.argtypes, split.restype = [w.LPCWSTR, c.POINTER(c.c_int)], c.POINTER(w.LPWSTR)
        argv = split(c.wstring_at(value.buffer, value.length//2), c.byref(argc))
        if not argv:
            raise c.WinError(c.get_last_error())
        try:
            existing = argv[:argc.value]
        finally:
            local_free(argv)
        expected = host_args(cfg, session, receipt, 'cloud-write')
        if [os.path.normcase(x) for x in existing] != [os.path.normcase(x) for x in expected] or wait_process(h, 0) != 258:
            raise ValueError('Legacy PID is not the exact enrolled disposable host')
        mount = mount_info(cfg)
        event('legacy-verified', pid=cfg.legacy_pid, **mount)
        def shutdown():
            if not terminate(h, 0):
                raise c.WinError(c.get_last_error())
            if wait_process(h, 20000) != 0:
                raise RuntimeError('Legacy host did not exit after flush and dismount')
        if cfg.discard_legacy:
            # Explicit discard of the previous disposable experiment only; never counted as a clean stop.
            with device(mount['path']) as disk:
                current = disk_identity(disk, cfg.volume, cfg.product, cfg.logical)
                if (str(current[1]) != mount['partition'] or disks(cfg.product) != [mount['path']]
                    or find_volume(current) != mount['volume'] or wait_process(h, 0) != 258):
                    raise ValueError('Legacy device identity changed before disposable discard')
                shutdown()
            wait_ready(cfg, False)
            event('legacy-discarded', clean_stop=False)
        else:
            stop(cfg, mount, shutdown)
    finally:
        close(h)


def rearm_transport(cfg, session):
    # UI Automation reads only our probe window's status, not browser content or credentials.
    import comtypes.client as cl
    from comtypes.gen import UIAutomationClient as ui
    automation = cl.CreateObject(ui.CUIAutomation, interface=ui.IUIAutomation)
    match = automation.CreatePropertyCondition(30002, session['pid'])
    win = automation.GetRootElement().FindFirst(2, match)
    if not win or not win.CurrentName.startswith('TeraBox connection'):
        raise RuntimeError('Authenticated transport owner window is unavailable')
    status = win.FindFirst(4, automation.CreatePropertyCondition(30011, 'SignInStatus'))
    button_match = automation.CreatePropertyCondition(30005, 'Serve writable cloud disk')
    limit = time.monotonic()+20
    while True:
        button = win.FindFirst(4, button_match)
        if button and status and button.CurrentIsEnabled:
            break
        if time.monotonic() >= limit:
            raise RuntimeError('Authenticated owner did not release the previous transport within 20 seconds')
        time.sleep(0.25)
    button.GetCurrentPattern(10000).QueryInterface(ui.IUIAutomationInvokePattern).Invoke()
    limit = time.monotonic()+90
    while time.monotonic() < limit:
        match = re.fullmatch(r'Cloud pipe ([a-f0-9]{32}); data chunks 0; data bytes 0', status.CurrentName)
        if match and match[1] != session['pipe']:
            session['pipe'] = match[1]
            event('transport-ready', owner=session['pid'])
            return
        time.sleep(0.5)
    raise RuntimeError('Authenticated transport did not rearm before its deadline')


def cycle(cfg):
    if cfg.partition is None:
        raise ValueError('An independently enrolled GPT partition GUID is required')
    if not c.windll.shell32.IsUserAnAdmin():
        raise RuntimeError('Run elevated via standard UAC')
    session = json.loads(cfg.session.read_text(encoding='utf-8-sig'))
    cache = Path(session['cache'])
    receipt = json.loads(Path(session['receipt']).read_text(encoding='utf-8-sig'))
    if (uuid.UUID(session['volume']) != cfg.volume or session['logical'] != cfg.logical or session['budget'] != 40 << 20
        or not re.fullmatch('[0-9a-f]{32}', session['pipe']) or not re.fullmatch('[0-9a-f]{64}', receipt['Sha256'])):
        raise ValueError('Transport and disposable volume enrollment mismatch')
    if cfg.command == 'detach-legacy':
        if not cfg.legacy_pid:
            raise ValueError('Detach requires the previous disposable host PID')
        return detach_legacy(cfg, session, receipt)
    service = sp.run([str(WINDOWS/'sc.exe'), 'start', 'WinSpd'], capture_output=True, text=True, timeout=10)
    if service.returncode not in (0, 1056):  # ERROR_SERVICE_ALREADY_RUNNING
        raise RuntimeError(service.stdout.strip() or service.stderr.strip())
    if disks(cfg.product):
        raise RuntimeError('An owned WinSpd interface is already present; refuse a second host')
    if cfg.rearm:
        rearm_transport(cfg, session)
    def start(index):
        # WinSpd independently authenticates the pipe peer PID and verifies the receipt and cache binding.
        if disks(cfg.product):
            raise RuntimeError('An owned interface is already present before host launch')
        # The host and authenticated UI both use the validated binding for cloud-resume.
        args = host_args(cfg, session, receipt, 'cloud-resume' if cache.exists() else 'cloud-write')
        stdout = cfg.session.parent/f'{cfg.log_prefix}-{index}.out'
        with stdout.open('xb') as out, (cfg.session.parent/f'{cfg.log_prefix}-{index}.err').open('xb') as err:
            child = sp.Popen(args, stdin=sp.PIPE, stdout=out, stderr=err, env=dict(os.environ, LDV2_TRACE_CALLBACKS='1'))
        event('host-start', pid=child.pid, index=index)
        end = time.monotonic()+35
        while True:
            with stdout.open(encoding='utf-8') as out:
                line = out.readline(4096)
            if line.endswith('\n'):
                ack = json.loads(line)
                if (ack['volumeId'] != str(cfg.volume) or ack['productId'] != cfg.product or ack['logical'] != cfg.logical
                    or ack['budget'] != session['budget'] or ack['allocated'] > session['budget'] or not ack['writable']):
                    raise ValueError('WinSpd host acknowledgement does not match enrollment')
                event('host-ack', index=index)
                break
            if child.poll() is not None or time.monotonic() >= end:
                raise RuntimeError(f'WinSpd did not acknowledge startup (exit={child.returncode}); see host stderr')
            time.sleep(0.25)
        mount = wait_ready(cfg, True, child)
        event('ready', index=index, **mount)
        return child, mount
    def shutdown(child):
        child.stdin.write(b'shutdown\n')
        child.stdin.flush()
        # The host returns only after publishing its remaining dirty chunks.
        child.wait(timeout=cfg.deadline)
        if child.returncode != 0:
            raise RuntimeError(f'WinSpd shutdown exited {child.returncode}')
    child, mount = start(0)
    if cfg.command == 'run':
        index = 0
        while True:
            command = sys.stdin.readline()
            if not command or command.strip() == 'stop':
                stop(cfg, mount, lambda: shutdown(child))
                return
            if command.strip() == 'restart':
                stop(cfg, mount, lambda: shutdown(child))
                rearm_transport(cfg, session)
                index += 1
                child, mount = start(index)
            elif command.strip() == 'status':
                event('ready', index=index, **wait_ready(cfg, True, child))
            else:
                event('commands', available=['status', 'stop', 'restart'])
    for i in range(1, cfg.cycles+1):
        stop(cfg, mount, lambda: shutdown(child))
        rearm_transport(cfg, session)
        child, mount = start(i)
        event('cycle-pass', cycle=i)
    stop(cfg, mount, lambda: shutdown(child))
    event('pass', cycles=cfg.cycles, payload_bytes=0)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('command', choices=['inventory', 'probe', 'run', 'cycle', 'detach-legacy'])
    parser.add_argument('volume', type=uuid.UUID)
    parser.add_argument('logical', type=int)
    parser.add_argument('--partition', type=uuid.UUID)
    parser.add_argument('--assign', action='store_true')
    parser.add_argument('--legacy-pid', type=int)
    parser.add_argument('--discard-legacy', action='store_true')
    parser.add_argument('--rearm', action='store_true')
    parser.add_argument('--handle-tool', type=Path, help='Absolute path to a verified Sysinternals Handle executable')
    parser.add_argument('--log-prefix', default='lifecycle-host')
    parser.add_argument('--session', type=Path)
    parser.add_argument('--dotnet', type=Path)
    parser.add_argument('--host', type=Path)
    parser.add_argument('--deadline', type=int, choices=range(5, 301), default=180, metavar='SECONDS')
    parser.add_argument('--cycles', type=int, choices=(1,2,3), default=3)
    cfg = parser.parse_args()
    cfg.product = 'LDV2-' + cfg.volume.hex[:10]
    if cfg.discard_legacy and cfg.command != 'detach-legacy':
        parser.error('--discard-legacy requires detach-legacy')
    if cfg.handle_tool is not None and not (cfg.handle_tool.is_absolute() and cfg.handle_tool.is_file()):
        parser.error('Handle path must be an existing absolute path')
    if not re.fullmatch(r'[a-zA-Z0-9-]+', cfg.log_prefix):
        parser.error('Invalid log prefix')
    try:
        if cfg.command == 'inventory':
            inventory(cfg)
        elif cfg.command == 'probe':
            event('probe', mount=mount_info(cfg, cfg.assign and c.windll.shell32.IsUserAnAdmin() and cfg.partition is not None))
        else:
            inventory(cfg)
            if not all(x is not None and x.is_file() for x in (cfg.session, cfg.dotnet, cfg.host)):
                raise ValueError('Cycle requires an authenticated transport session, dotnet and WinSpd host paths')
            cycle(cfg)
    except (OSError, ValueError, RuntimeError, sp.SubprocessError, struct.error) as exc:
        event('error', type=type(exc).__name__, win32=getattr(exc, 'winerror', None), message=str(exc))
        return 2 if isinstance(exc, ValueError) else 1
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
