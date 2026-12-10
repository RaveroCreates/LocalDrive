# V2 validation and release gates

Status: planned unless explicitly marked measured in [BENCHMARKS.md](BENCHMARKS.md). These are gates for choosing and later releasing an architecture, not evidence of compatibility.

## 1. Filesystem/device correctness before Steam

Run identical fixtures on native NTFS, an exact verified V1 release, custom WinFsp and NTFS/block candidates. Record OS/driver/engine hashes, mount options, file share/access flags and NTSTATUS/Win32 codes. Keep test data isolated and checked by an independent reader after remount.

| Area | Required checks |
|---|---|
| Namespace | Create/delete, zero-byte file, empty directories, case sensitivity/collision, Unicode, rename, directory rename, replace-existing, cross-directory staging |
| Allocation | Allocation size vs EOF vs valid data length; 64-bit sizes through 150 GB; sparse holes, shrink/reextend zeroing, disk-full and cloud-quota-full errors |
| Random I/O | Unaligned and cross-block reads/writes; overwrites; concurrent disjoint/overlapping access; short reads; cancellation; checksummed readback |
| Windows semantics | Memory-mapped read/write/executable loading; byte locks, share modes, oplocks, delete-on-close, cleanup vs close; handle lifetime after rename/deletion; service/user/elevated visibility |
| Commit | Appmanifest temporary write -> flush -> replacement; readers during replacement; staged multi-file visibility; independently reopen remote-backed data |
| Quota | 1/2/5/10 GB **total engine disk budget**, clean+dirty+metadata+WAL+temporary work; pinned data; recovery/compaction headroom; available OS disk ~10 GB; hold files larger than cache open |
| Network | Disconnect, delayed/failed/malformed ranges, short bodies, HTTP 200 to Range, expired URLs, throttling, retries, lost acknowledgment, stale listings |
| Recovery | Kill provider/engine at every journal/object/root-commit boundary; restart twice; VM hard reset/power loss; corrupt/truncated journal; checksum mismatch; disk full during recovery; pending writes must survive according to documented durability contract |
| Block candidate | NTFS journal ordering, flush/FUA/barriers, sector atomicity, UNMAP, read-after-write and cancellation; reboot/remount and filesystem integrity check on disposable volume |
| Security | Path/device/ADS traversal, ACL denial across accounts, remote-control auth, invalid metadata lengths, signed dependency tampering, unauthorized mounts; keep protections on |

The current harness covers a subset. A 150 GiB sparse size on native NTFS does not meet the large-file/large-game gate on a cloud-backed engine. Do not run physical preallocation of 150 GB on a machine with ~10 GB free.

## 2. Provider and durable-store gates

Follow the disposable-directory TeraBox experiment in [ARCHITECTURE.md](ARCHITECTURE.md). Confirm partial download correctness, safe concurrency, stable chunk addressing, commit visibility, resumed transfers and quota behavior. Use independently checked random data and SHA-256, not only provider responses.

Then implement the smallest persistent cache spike: pre-reserved space, checksummed journal, immutable chunks, generationed map/root publication, crash-safe replay and bounded recovery. Demonstrate dirty data preservation and forward progress under quota exhaustion before building predictive caching. Compare small chunk sizes using byte-equivalent traces; avoid assuming API-level multipart means incremental updates.

## 3. Steam and gameplay sequence

After filesystem/device checks pass, use an explicitly designated test account/library and legitimate free games. Do not modify executables, DRM, anti-cheat or Steam validation.

1. Create library from Steam normally, confirming drive visibility for service and ordinary user.
2. Install a small free game; capture sanitized failure codes and timing.
3. Verify files from Steam; compare independent integrity sample/full manifest where allowed.
4. Launch and actually play a repeatable scene for a documented duration; record cold/warm launch, loading, FPS and stutters.
5. Apply a real update; verify; repeat gameplay. A fabricated rewrite is not a Steam update test.
6. Exit safely, restart LocalDrive/Windows, then launch and play again.
7. Repeat for a game and individual assets larger than each configured cache budget. Observe physical peak disk continuously, including dirty uploads and staging.
8. Progress toward 150 GB and multiple game engines. Add games with anti-cheat only through ordinary supported use, recording failure rather than attempting circumvention.

## 4. Game compatibility matrix

No game was installed, launched or played in this phase. Do not turn these placeholders into passes.

| Game / exact build | Engine | Size | Cache / provider / network | Install | Verify | Play + duration | Update | Restart/replay | Status |
|---|---|---:|---|---|---|---|---|---|---|
| Small free title, not selected | Unknown | Unknown | Not run | Not run | Not run | Not run | Not run | Not run | Pending |
| Title larger than cache, not selected | Unknown | Unknown | Not run | Not run | Not run | Not run | Not run | Not run | Pending |
| Progressively larger title toward 150 GB, not selected | Unknown | Unknown | Not run | Not run | Not run | Not run | Not run | Not run | Pending |

Each eventual row must link raw evidence, dates, exact versions, CPU/RAM/storage/network environment, failure/error notes and repeat count. A pass covers that configuration, not all PC games.

## 5. Performance matrix

Compare native local storage, **exact hash-verified V1**, and each V2 candidate. Minimum budgets: 1, 2, 5 and 10 GB, subject to OS free-space reserve. Proposed controlled network points (not measurements): 10/50/100 Mbps downstream, 2/10/50 Mbps upstream; RTT 20/80/200 ms; an outage and loss/throttling case. Use an isolated network fixture/VM; do not alter the user's normal network without approval. Record actual achieved bandwidth/latency, not just configured limits.

For cold and warm scenarios, repeat at least three times and retain raw samples:

- Sequential and random read/write throughput, I/O sizes, concurrency, P50/P95/P99 latency; distinguish write acknowledgment, local durable flush and cloud-complete sync.
- Cache hit/miss and useful-prefetch ratios **by bytes and requests**, read/write amplification, eviction/stall count, dirty high-water mark.
- Install/verify/update duration and sustained rate; cold/warm startup/loading, scene duration, average FPS, 1% lows and defined frame-time stutter threshold (e.g. >50 ms), reproducible camera/input sequence.
- Peak **allocated** disk bytes across all cache/journal/metadata/temp/log directories, not just sparse logical sizes; sample frequently and track allocation events to avoid missing spikes.
- Process and whole-system CPU, peak working/private memory, OS cache effects, network bytes/utilization and cloud requests/retries/throttles. Record engine + provider processes, not UI alone.
- Capture power/thermal state, competing activity and target-hardware resource headroom. No claim of low resource use without measurements.

Report unsupported operations and timeouts as failures, not omitted samples. Do not compare warm buffered Python reads directly to remote cold-game behavior. Do not sum per-operation percentiles into an end-to-end percentile.

## 6. Release gate

No gaming-compatible V2 release until:
- architecture selection/design approved on actual comparative evidence;
- Windows 10 and 11 validated;
- persistent integrity/crash/backpressure/security gates passed;
- actual Steam install/verify/play/update/restart demonstrated, including games larger than cache;
- target-hardware resource/physical-disk budgets met;
- driver/license/dependency/installer audit resolved;
- reproducible signed/pinned dependency packaging, uninstall/upgrade/rollback and retained dirty-data handling tested;
- compatibility matrix and honest limitations published with a working installer.

An installer, successful mount, copied executable or completed Steam installation alone cannot satisfy this gate.
