"""THROWAWAY: Windows scratch-filesystem probe, not a mounted V2 implementation.
Run: python prototypes/fs_probe.py --root D:/v2 --output docs/research/results/native.json
Only a new TemporaryDirectory is modified. No volume formatting or mount changes.
"""
import argparse
import concurrent.futures
import ctypes
from ctypes import wintypes
import hashlib
import json
import math
import mmap
import msvcrt
import os
from pathlib import Path
import platform
import random
import subprocess
import sys
import tempfile
import time

MIB = 1024**2
K32 = ctypes.WinDLL('kernel32', use_last_error=True) if os.name == 'nt' else None
if K32:
    K32.DeviceIoControl.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.c_void_p,
        wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    K32.DeviceIoControl.restype = wintypes.BOOL
    K32.SetFileInformationByHandle.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    K32.SetFileInformationByHandle.restype = wintypes.BOOL
    K32.GetCompressedFileSizeW.argtypes = [wintypes.LPCWSTR, ctypes.POINTER(wintypes.DWORD)]
    K32.GetCompressedFileSizeW.restype = wintypes.DWORD


def allocated(path):
    high = wintypes.DWORD()
    ctypes.set_last_error(0)
    low = K32.GetCompressedFileSizeW(str(path), ctypes.byref(high))
    if low == 0xffffffff and ctypes.get_last_error():
        raise ctypes.WinError(ctypes.get_last_error())
    return (high.value << 32) | low


def run(root, large_sparse=False):
    results = []
    def check(name, action):
        start = time.perf_counter()
        print('START ' + name, flush=True)
        try:
            detail = action()
            results.append(dict(name=name, status='pass', elapsed_ms=(time.perf_counter()-start)*1000, detail=detail))
            print('PASS ' + name, flush=True)
        except Exception as error:
            results.append(dict(name=name, status='fail', error_type=type(error).__name__,
                                winerror=getattr(error, 'winerror', None), error=str(error).replace(str(root), '<scratch>')))

    def empty():
        p = root/'empty'; p.touch(); assert p.stat().st_size == 0
        assert p.read_bytes() == b''; p.unlink(); assert not p.exists()
    check('create_zero_byte_read_delete', empty)

    def allocation():
        p = root/'allocation'
        with p.open('w+b', buffering=0) as f:
            size = ctypes.c_longlong(64*MIB)
            handle = msvcrt.get_osfhandle(f.fileno())
            if not K32.SetFileInformationByHandle(handle, 5, ctypes.byref(size), ctypes.sizeof(size)):
                raise ctypes.WinError(ctypes.get_last_error())
            # Allocation size and EOF are different Windows operations.
            before_eof = p.stat().st_size
            f.truncate(64*MIB); f.seek(31*MIB); f.write(b'proof'); os.fsync(f.fileno())
            f.seek(31*MIB); assert f.read(5) == b'proof'
            f.truncate(MIB); f.truncate(2*MIB); f.seek(MIB)
            assert f.read(4096) == bytes(4096)
        p.unlink()
        return {'requested_allocation_bytes':64*MIB, 'eof_after_allocation':before_eof}
    check('allocation_size_eof_random_write_truncate_zero_extend', allocation)

    def sparse():
        p = root/'sparse'
        with p.open('w+b', buffering=0) as f:
            returned = wintypes.DWORD()
            if not K32.DeviceIoControl(msvcrt.get_osfhandle(f.fileno()), 0x900C4,
                                       None, 0, None, 0, ctypes.byref(returned), None):
                raise ctypes.WinError(ctypes.get_last_error())
            size = 150*1024**3
            # CPython truncate uses _chsize_s; set sparse EOF without CRT zero-filling.
            eof = ctypes.c_longlong(size)
            if not K32.SetFileInformationByHandle(msvcrt.get_osfhandle(f.fileno()), 6,
                                                 ctypes.byref(eof), ctypes.sizeof(eof)):
                raise ctypes.WinError(ctypes.get_last_error())
            assert p.stat().st_size == size
            assert allocated(p) < MIB
            f.seek(size-4096); f.write(b'Z'*4096); os.fsync(f.fileno())
            f.seek(75*1024**3); assert f.read(4096) == bytes(4096)
            f.seek(size-4096); assert f.read(4096) == b'Z'*4096
            physical = allocated(p)
            assert physical < MIB
        p.unlink()
        return {'logical_bytes':size, 'data_allocation_bytes':physical,
                'note':'Sparse EOF, NOT 150 GiB physical preallocation or game data.'}
    if large_sparse:
        check('150_gib_sparse_zero_hole_and_tail', sparse)
    else:
        results.append({'name':'150_gib_sparse_zero_hole_and_tail', 'status':'skipped',
                        'reason':'Requires explicit --large-sparse on a native NTFS scratch volume, never a cloud mount.'})

    def mapped():
        p = root/'mapped'; p.write_bytes(bytes(MIB))
        with p.open('r+b') as f:
            with mmap.mmap(f.fileno(), 0) as m:
                m[65536:65540] = b'game'; m.flush()
            os.fsync(f.fileno())
        with p.open('rb') as f:
            f.seek(65536); assert f.read(4) == b'game'
        p.unlink()
    check('memory_mapped_write_flush_reopen', mapped)

    def concurrent_access():
        p = root/'concurrent'; p.write_bytes(bytes(MIB))
        def writer(i):
            data = bytes([i+1])*65536
            with p.open('r+b', buffering=0) as f:
                f.seek(i*65536); assert f.write(data) == len(data); os.fsync(f.fileno())
            return i, data
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
            expected = list(pool.map(writer, range(16)))
        with p.open('rb') as f:
            for i, data in expected:
                f.seek(i*65536); assert f.read(65536) == data
        p.unlink()
    check('four_threads_disjoint_random_access', concurrent_access)

    def locking():
        p = root/'locked'; p.write_bytes(b'lock')
        with p.open('r+b', buffering=0) as f:
            msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
            code = ('import sys,msvcrt; f=open(sys.argv[1],"r+b",buffering=0)\n'
                    'try: msvcrt.locking(f.fileno(),msvcrt.LK_NBLCK,1)\n'
                    'except OSError: sys.exit(0)\nelse: sys.exit(2)')
            child = subprocess.run([sys.executable, '-c', code, str(p)], capture_output=True, timeout=15)
            assert child.returncode == 0, child.stderr.decode(errors='replace')
            f.seek(0); msvcrt.locking(f.fileno(), msvcrt.LK_UNLCK, 1)
        p.unlink()
    check('cross_process_byte_range_lock_denial', locking)

    def staged():
        rng = random.Random(312990); expected = {}
        for n in range(112):
            rel = Path(str(n%7))/str(n)
            p = root/'downloading'/rel; p.parent.mkdir(parents=True, exist_ok=True)
            data = rng.randbytes(65536+n); p.write_bytes(data)
            expected[rel] = hashlib.sha256(data).digest()
        for rel, digest in expected.items():
            p = root/'downloading'/rel; assert hashlib.sha256(p.read_bytes()).digest() == digest
            to = root/'common'/rel; to.parent.mkdir(parents=True, exist_ok=True)
            p.rename(to); assert not p.exists(); assert hashlib.sha256(to.read_bytes()).digest() == digest
        manifest = root/'appmanifest_test.acf'; manifest.write_bytes(b'old')
        temporary = root/'appmanifest_test.tmp'; temporary.write_bytes(b'new')
        os.replace(temporary, manifest); assert manifest.read_bytes() == b'new'
        return {'file_hashes_checked_before_and_after_move':112,
                'note':'Replacement result checked; concurrent-reader atomicity and crash ordering not tested.'}
    check('112_staged_moves_hashes_and_manifest_replacement', staged)

    def crash():
        p = root/'crash'
        code = ('import os,sys; f=open(sys.argv[1],"wb",buffering=0); '
                'f.write(b"durable-marker"); os.fsync(f.fileno()); os._exit(23)')
        result = subprocess.run([sys.executable, '-c', code, str(p)], timeout=15)
        assert result.returncode == 23; assert p.read_bytes() == b'durable-marker'; p.unlink()
        return 'Abrupt child-process exit after fsync; NOT power loss, OS crash or engine recovery.'
    check('fsync_survives_writer_process_exit', crash)

    def benchmark():
        p = root/'benchmark'; data = random.Random(19).randbytes(MIB); size = 32*MIB
        start = time.perf_counter()
        with p.open('wb', buffering=0) as f:
            for _ in range(32): assert f.write(data) == len(data)
            os.fsync(f.fileno())
        write_seconds = time.perf_counter()-start
        start = time.perf_counter()
        with p.open('rb', buffering=0) as f:
            for _ in range(32): assert f.read(MIB) == data
        read_seconds = time.perf_counter()-start
        latencies = []; rng = random.Random(20)
        with p.open('rb', buffering=0) as f:
            for _ in range(2000):
                offset = rng.randrange(size//4096)*4096
                start = time.perf_counter_ns(); f.seek(offset); value = f.read(4096)
                latencies.append((time.perf_counter_ns()-start)/1000)
                pos = offset % MIB; assert value == data[pos:pos+4096]
        latencies.sort()
        p.unlink()
        return {'size_bytes':size, 'sequential_write_mib_s_including_fsync':32/write_seconds,
                'sequential_read_mib_s_including_validation':32/read_seconds,
                'random_4k_read_us':{str(q):latencies[math.ceil(q*len(latencies))-1] for q in [.5,.95,.99]},
                'samples':len(latencies), 'note':'OS cache enabled, warm reads, Python overhead. Not physical-disk or cloud throughput.'}
    check('warm_buffered_io_smoke_benchmark', benchmark)
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--large-sparse', action='store_true', help='Native NTFS only; never use on a cloud mount')
    args = parser.parse_args()
    if os.name != 'nt': parser.error('Windows only')
    root = args.root.resolve(strict=True)
    if not root.is_dir(): parser.error('root must be an existing scratch parent directory')
    if sys.flags.optimize: parser.error('Do not use -O: assertions are checks')
    start = time.perf_counter(); cpu = time.process_time()
    with tempfile.TemporaryDirectory(prefix='LocalDrive-THROWAWAY-', dir=root) as scratch:
        results = run(Path(scratch), large_sparse=args.large_sparse)
    report = {'prototype':'native-windows-filesystem', 'utc':time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()),
              'os':platform.platform(), 'python':platform.python_version(),
              'wall_seconds':time.perf_counter()-start, 'parent_cpu_seconds':time.process_time()-cpu,
              'results':results, 'scratch_removed':True,
              'excluded':['cloud','Steam','gameplay','power loss','V2 engine','cold disk benchmark']}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2)+'\n', encoding='utf-8')
    print(json.dumps(report, indent=2))
    return int(any(x['status'] == 'fail' for x in results))

if __name__ == '__main__':
    sys.exit(main())
