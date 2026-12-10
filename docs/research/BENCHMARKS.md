# Initial prototype measurements

2026-12-10. These are small smoke experiments, **not release benchmarks**.

## Environment

- Windows 11 Pro, `10.0.26200`; installed engine reports kernel `10.0.26200.9974`.
- Intel Core i5-8250U, 4 cores / 8 logical processors.
- Reported physical RAM: 21,351,100,416 bytes (~19.89 GiB), not an imposed 19 GB limit.
- D: NTFS; ~44.8 GB free, **not** constrained to the requested ~10 GB free-space baseline.
- Python 3.13.17; Windows PowerShell 5.1; .NET 10 runtime available, **no .NET SDK**.
- Installed WinFsp 2.2.26323.ada6de1. Steam executable present, but neither launched nor used.
- Existing installed Rclone `v1.75.2-DEV`, Go 1.27.0, `cmount`; SHA-256 `50d3e0a30d03678e02d0b65bb82f9ee5896681478f16cf66b34a71f8e0bed153`.
- The engine was **not independently matched to a released archive**. Its local-backend results are not an exact V1.4.1-vs-V2 comparison.

No driver/software installation, credential access, provider traffic or existing mount modification. The Rclone experiment created and removed its own scratch mount, empty configuration, local backing directory and VFS cache. Its control API used per-run credentials on loopback. Original source and release workflows stayed unchanged.

## Reproduce

Run from the repository, with Python on Windows:

```powershell
python prototypes/fs_probe.py --root D:/v2 --large-sparse --output docs/research/results/native-ntfs.json
python prototypes/cache_model.py --output docs/research/results/cache-model.json
python prototypes/rclone_probe.py --output docs/research/results/rclone-local.json
python -m unittest discover -s prototypes -p cache_model.py -v
python -m py_compile prototypes/fs_probe.py prototypes/cache_model.py prototypes/rclone_probe.py
git diff --check
```

`--large-sparse` is opt-in and intended **only for native NTFS scratch storage**. Do not point it at a cloud mount: its backend might materialize or upload the entire logical file. Without this flag the large-sparse check is skipped. All normal test data lives inside new temporary directories. Do not run with Python `-O` (assertions are checks).

The Rclone probe defaults to the existing LocalDrive engine under `%LOCALAPPDATA%`; `--engine` selects another already-validated binary. It needs installed WinFsp 2.2 support and a free drive letter R:–Z:. It does not install dependencies. Review the script before running on a different machine. If interrupted externally, inspect only its uniquely named scratch mount/process/directories; do not kill all Rclone processes or delete unrelated caches.

## Actual results

Raw machine-readable evidence:
- [Native NTFS](results/native-ntfs.json): **9 passed**.
- [Rclone / WinFsp local backend](results/rclone-local.json): **8 passed, 1 deliberately skipped** (150 GiB sparse growth).
- [Cache model](results/cache-model.json): **8 checks passed**, nine modeled budget/block-size trace combinations.
- [Sparse API A/B](results/sparse-api-comparison.json): small diagnostic experiment described below.

Checks cover empty-file create/read/delete; 64 MiB Windows allocation request distinct from EOF; random write/read/flush/shrink/zero extension; mapped write/readback; four-thread disjoint access; cross-process byte-range lock denial; 112 staged moves with SHA-256 before/after; manifest replacement result; abrupt **writer-process** exit after fsync; and buffered I/O smoke timings.

The writer exit test does not terminate Rclone or the kernel and does not prove engine/power-loss recovery. The lock test is one byte-range conflict, not a complete sharing/oplock matrix. No generic path traversal or authorization fuzzing ran.

### Key compatibility observations

- Native NTFS: 150 GiB logical sparse EOF with one tail write used **65,536 allocated file-data bytes**. This is not 150 GiB physical preallocation or a 150 GB game.
- Local-backend mount: 112 staged-file checks and manifest replacement passed. That does not prove TeraBox rename semantics or remote persistence of those 112 files: they were validated through the mounted view.
- A separate 16 MiB object was allowed to upload, then its contents were verified directly in the local backing store; a separate zero-byte file also appeared there. **The local backend's empty-file success does not override TeraBox's source-confirmed empty-upload rejection.**
- Unauthenticated `core/version` request returned **HTTP 401** on the scratch RC endpoint. This checks the probe configuration, not every V1 endpoint or cross-user access case.
- With an **8,388,608-byte cleanup target**, a held-open 16 MiB file produced **16,789,733 bytes of observed cache-file allocation** after three one-second eviction intervals. This directly demonstrates soft-limit behavior. The sample is not a peak or a total-system disk measurement; it excludes NTFS metadata and backing storage.

### Final-run buffered timing comparison

Two successful smoke passes were run; the table and JSON retain the final pass, not a statistical aggregate.

| Metric | Native NTFS | Rclone local-backend / WinFsp |
|---|---:|---:|
| Sequential write, 32 MiB, including fsync | 235.82 MiB/s | 623.73 MiB/s |
| Sequential read, 32 MiB, including validation | 842.19 MiB/s | 104.69 MiB/s |
| 4 KiB random read P50 | 8.3 microseconds | 90.8 microseconds |
| 4 KiB random read P95 | 19.9 microseconds | 145.6 microseconds |
| 4 KiB random read P99 | 26.7 microseconds | 186.1 microseconds |
| Random read samples | 2,000 | 2,000 |

**Do not rank architectures from this table.** These are warm OS-buffered reads, small files, a single reported final run, Python validation/dispatch overhead and no isolated physical-disk measurements. Rclone's writeback boundary is not the same as native fsync-to-storage; the apparently faster mounted write is not evidence of better durable throughput. No cloud latency, remote sync barrier or gameplay is included. Custom WinFsp and native-NTFS block-device implementations do not exist yet and have no timing results.

### Cache-model interpretation

Real model assertions exercised:
- Dirty-only exhaustion raises backpressure without discarding data.
- Missing upload completion and unpublished mapping retain dirty state.
- Old/reordered upload completions cannot clean or replace a newer write.
- Repeated completion is idempotent.
- 2,000 random partial writes across 64 blocks retain correct bytes with only four payload slots.
- Unmapped regions return explicit model zeros; corrupt referenced objects fail checksum checks.
- Invalid writes do not mutate state.

These are **in-memory** objects and maps, not a durable store. There is no real concurrency, disk journal, physical-space accounting, network outage or recovery test. A 150 GiB logical address was read as a sparse hole without allocating that data.

The trace sweep uses a full sequential 150 GiB scan, ten passes over a synthetic 32 MiB startup set, then 10,000 uniform-random block accesses. Budgets: 1/2/10 GiB; blocks: 256 KiB/1 MiB/4 MiB. IDs only are stored; **no 1–10 GiB disk caches were created**. Each cache miss models one GET. The large scan dominates aggregate hit ratios (~0.19%–1.49%); these are not game hit rates. Different block sizes also change requested bytes, so these rows are not equivalent-workload throughput comparisons. Use byte-range game traces before choosing a block size.

## Failures encountered, not hidden

1. Initial native run timed out at 120 seconds while growing a sparse file through Python `truncate`; its scratch file had reached a **logical** size of 5,384,634,368 bytes. Physical allocation at timeout was not measured. The process was no longer running when checked; only the confirmed probe scratch directory was removed.
2. Source inspection showed CPython's Windows truncate calls `_chsize_s`. A 16 MiB A/B on sparse files measured Python truncate at 31.59 ms / 65,536 allocated bytes, versus Win32 `FileEndOfFileInfo` at 0.24 ms / 0 allocated bytes. Direct Win32 EOF growth was used for the large sparse test; corrected full run completed in 2.35 seconds. This is a test-harness discovery, **not a diagnosis of the historical Steam failure**. Sources: [CPython](https://github.com/python/cpython/blob/v3.13.0/Modules/posixmodule.c#L12661), [Microsoft sparse-file guidance](https://learn.microsoft.com/en-us/windows/win32/fileio/sparse-files).
3. A new repeated-upload-completion check exposed `KeyError` from removing an already-clean dirty marker. The throwaway model was corrected to discard idempotently; all eight checks then passed. No product code was changed.
4. Both delegated researchers lacked configured web tools. Direct research replaced those blocked lanes; no independent review claim is made.

## Not measured yet

Random write throughput; cold reads; full physical peak disk footprint; peak RAM; Rclone/whole-system CPU; real network utilization; provider request rates; install/update/verify speed; game startup/loading; average/1% low FPS; stutter counts; Windows 10; actual cache budgets 1–10 GB; throttled/failed networks; full engine/system crash recovery; custom WinFsp/block-device comparisons; exact V1-release comparison.

Native probe reports parent CPU seconds (0.625) but does not measure total CPU load, child CPU or kernel/engine resources. Do not interpret it as the game's remaining CPU budget. See [VALIDATION.md](VALIDATION.md) for the required full matrix.
