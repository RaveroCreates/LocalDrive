# LocalDrive V2 technical handoff

Captured 2026-12-11 from the repository, Git history, source, and recorded run artifacts. This is a continuation handoff, not a claim that Phase 5 passed. It contains no credentials, cookies, signed URLs, or tokens.

## 1. Repository state

- Repository: `D:/v2` (Windows path `D:\v2`).
- Working branch before this handoff: `v2/architecture-research`; branch is based on the untouched V1 history. `main` remains at `d8f37e5`.
- Latest implementation commit before this handoff: `f57bbf1 Allow approved regional redirects during reconnect`; parent `ef49a27 Reconnect writable cloud helper with page token`; writable overlay implementation `c84baa5 Add durable writable TeraBox cloud overlay`.
- Before writing this file, `git status --porcelain=v1 --untracked-files=all` was empty. There were no implementation changes to checkpoint. The only planned tracked change is this handoff document; commit it locally after `git diff --check`. Do not push.
- Ignored `.pi/research-cache/` contains the local SDK, WinSpd SDK artifacts, helper binaries, test arenas and live reports. They are not tracked or a source of credentials; session cookies/tokens must not be copied into this document or logs.

### Build and verification commands

Run only when implementation work resumes; no build or test was run while preparing this handoff.

```powershell
$dotnet = 'D:\v2\.pi\research-cache\dotnet-10.0.405\dotnet.exe'
& $dotnet build D:\v2\prototypes\phase2\LocalDriveV2.Core\LocalDriveV2.Core.csproj -c Release
& $dotnet build D:\v2\prototypes\phase2\LocalDriveV2.TeraBoxProbe\LocalDriveV2.TeraBoxProbe.csproj -c Release
& $dotnet build D:\v2\prototypes\phase2\LocalDriveV2.WinSpd\LocalDriveV2.WinSpd.csproj -c Release
& $dotnet run --project D:\v2\prototypes\phase2\LocalDriveV2.Tests -c Release -- --suite all --arena-1g
& $dotnet run --project D:\v2\prototypes\phase2\LocalDriveV2.Tests -c Release -- --suite cloud-overlay

Set-Location D:\v2\prototypes\phase2\Provider
go test .
go test -tags v1backend .
```

The WinSpd project needs its managed SDK (`WinSpdRoot` MSBuild property or the installed WinSpd SDK). Building the pinned Go helper from the repository root is `& D:\v2\prototypes\phase2\Provider\Build-V1Helper.ps1`; it expects the exact pinned source archive already materialized in ignored `.pi/research-cache/rclone-extra/`.

Historical results: Release builds for the core/probe/WinSpd projects completed with 0 warnings/errors; full local suite `--suite all --arena-1g` passed 154 assertions across all four configured chunk sizes; focused cloud-overlay suite passed 22 assertions; standard Go suite passed 11 tests and pinned `v1backend` suite passed 19 tests. These are prior session results, not rerun for this handoff. Exact invocation and environment may differ from current fresh gateway.

## 2. Architecture and data flow

The V2 work is isolated under `prototypes/phase2/`; V1 product sources and releases are preserved. Current selected prototype is a shared persistent block store with a WinSpd adapter, Windows-native NTFS, and a pinned Go helper for TeraBox object calls.

```text
TeraBox WebView2 session
  -> C# probe captures scoped cookies + page token in memory
  -> TeraBoxTransport launches pinned Go helper over framed stdin/stdout
  -> immutable objects and digest-root manifest in disposable TeraBox namespace
  -> CloudBlockPipe (current-user-only named pipe)
  -> CloudBlockReader + local ArenaChunkStore cache/overlay
  -> WinSpd callbacks (4 KiB sectors)
  -> Windows NTFS
  -> ordinary files / Steam (Steam not tested)
```

Responsibilities and source map:

- `LocalDriveV2.Core/StoreContracts.cs`: chunk size/options, content-object and ownership contracts, transport interface, store exceptions.
- `ChunkStore.cs` + `Journal.cs`: earlier append-only logical store probe. It is not the WinSpd backing store.
- `BoundedArena.cs`: fixed-size, preallocated, non-sparse/non-compressed NTFS file and verified allocation budget.
- `ArenaChunkStore.cs`: integrated checksummed chunk map, copy-on-write slot allocation, WAL/checkpoint/superblock recovery, durable flush.
- `Provider/ArenaCloudCheckpoint.cs`: explicit publish/restore of mapped immutable chunks and a versioned root manifest. Restore stages into a new arena and promotes only after chunk validation.
- `Provider/CloudBlockPipe.cs`: manifest-limited local pipe; read-only block loading and writable local overlay plus asynchronous remote root synchronization.
- `Provider/TeraBoxTransport.cs`: bounded C# framing/client, transport invocation and typed failures; does not connect to the network itself.
- `LocalDriveV2.TeraBoxProbe/Program.cs`: WebView2 sign-in, route and cookie extraction, session verification, page-token handoff, cloud service actions.
- `LocalDriveV2.WinSpd/Program.cs`: WinSpd host; local or cloud-backed callbacks, 4 KiB sector validation, sense/error mapping, flush and unmap behavior.
- `LocalDriveV2.Tests/`: console assertion suites, process-kill recovery and cloud-overlay cases.
- `Provider/main.go`, `put_v1.go`, `login_v1.go`, `v1_login_overlay.go.txt`: helper protocol, host policy, V1-pinned upload/download operations, bounded diagnostics, login wrapper.

Important source/report references are included as links in the handoff sections below. The adapters share `ArenaChunkStore`; they do not share a different filesystem implementation.

## 3. Implemented functionality (Phase 1 through current Phase 5 code)

### Phase 1 and Phase 2 plan

- `a0a67cb`: comparative architecture research and local probes; Rclone VFS did not honor a strict cache bound (a held-open 16 MiB object exceeded an 8 MiB target). No production architecture was selected at that point.
- `87dc687`: phase plan/spec and preflight/review reports.
- The operator subsequently selected WinSpd/native NTFS for the implementation track. The custom WinFsp comparison was not built.

### Persistent store and local adapter

- `e923052`: added the core stores, arena allocation, WinSpd host baseline, provider helper and test harness.
- `27496b4`: mounted the bounded arena through WinSpd and NTFS; added guarded local test scripts.
- `7b30c2c`: write-profile instrumentation, a small duplicate-copy reduction, and identity-checked safe stop/dismount tooling.
- The arena is configured for a 150 GiB logical device while physically reserving a bounded local file. This does not mean a 150 GiB game or Steam is supported.

### TeraBox provider and cloud checkpoints

- `d849ef6`: V1-pinned binary upload/readback and immutable chunk/root checkpoint publish/restore wiring.
- `f78c8f4`: live restore and native NTFS verification.
- `de5085d`: on-demand, read-only cloud block serving and WinSpd `cloud-read` mode.
- `c84baa5`: writable overlay implementation, sync worker, cache reclamation, receipt binding/recovery and error mapping. This is implementation plus local tests; it has not passed its required live writable stage.
- `ef49a27`, `f57bbf1`: same-WebView reconnect/page-token path and regional redirect validation.

### Live fresh-object attempt in the latest session

- Authenticated WebView session was accepted; page token was passed only in memory after navigating to the signed-in files page.
- One new 65,536-byte disposable object was uploaded. TeraBox confirmed create/MD5 and the helper matched exact path and size.
- Independent download then failed. The object remains in the disposable namespace; no deletion was attempted.
- The old Phase 4 receipt was not retried in this attempt. No code was changed; no writable feature or Phase 5 completion was recorded.

## 4. Verified vs unverified

### Offline verification (previously run)

- Core/storage suites over 262,144, 1,048,576, 4,194,304 and 16,777,216-byte chunks; full `all`/1 GiB run: 154 assertions. It includes eight controlled process kills around WAL and superblock publication, data verification at the end of the 150 GiB logical address space, saturation, checkpoint rollover and slot reuse.
- `cloud-overlay`: 22 assertions including pressure/reclamation, reopen byte verification, interrupted remote-root publication, and child-process termination with acknowledged local dirty data.
- Go helper offline suites: standard 11 tests; pinned V1 helper 19 tests. Release C# builds completed with zero warnings/errors.
- `git diff --check` was clean before preparing this file.

### Live verification (prior recorded evidence)

- Native NTFS/WinSpd local tests passed on a disposable 1 GiB logical device: filesystem recognition, fixture write/hash, ACL deny/restore, 8 MiB allocation check, 16 flushed random 4 KiB writes, dismount/reopen hashes, and safe dismount. The arena file allocation was 133,967,872 bytes under a 134,217,728-byte budget. Timing samples are in `docs/research`/ignored JSON; they are not benchmarks.
- Phase 4 TeraBox checkpoint: receipt SHA-256 `3fb8ab05a632ca3961a67f5dc331d60001cc73ae1dd9512c6e218952d3230ee6`, length 2,124, 52 mapped chunks of 256 KiB (13 MiB logical chunk payload). Explicit restore completed into a fresh local arena. Native NTFS fixture readback: 1,048,576 bytes, SHA-256 `91EDB83A5CC73D795A57DAE8E87B623EB6F86F80A0209631B564624772993CC1`.
- Phase 4 on-demand read-only cloud mount used that receipt and a fresh 128 MiB arena. Windows reported NTFS/read-only; manifest mapped 52 chunks; zero chunks before mount; 10 fetched through mount setup and 4 during fixture read; 14 total / 3,670,016 bytes; same 1 MiB SHA-256; safe dismount passed.
- Latest 64 KiB TeraBox object: upload committed, MD5 matched; independent readback failed with the 403/113 sequence detailed in section 7. Therefore it is not a verified cloud object for a checkpoint.

### Implemented but unverified live

- Writable disk callback path, immediate durable local write acknowledgment, automatic sync, cache-capacity backpressure, clean-chunk reclamation, durable cloud flush, remote root advancement, pending binding recovery and fresh-cache remount have offline coverage only. **No successful live writable mount or write has occurred.**
- Fresh NTFS disk identity and remount for the current Phase 5 run; complete Steam behavior; WinFsp adapter; Windows 10; power-loss recovery; sustained performance and production packaging.

## 5. Storage engine and cloud cache

### Geometry and allocation

- Supported arena chunk sizes: 256 KiB, 1 MiB, 4 MiB, 16 MiB. Cloud checkpoint/block transport is currently fixed at 256 KiB (`CloudBlockPipe.ChunkBytes`).
- `BoundedArena` reserves one fixed `arena.bin` and checks Windows allocation size, filesystem, sparse/compressed attributes, header geometry and length on reopen. Regions include header, two superblocks, two WAL epochs, two checkpoint banks, workspaces and progress space; remaining bytes form fixed-size chunk slots.
- The WinSpd disk advertises 4 KiB sectors, one sector per callback, no driver cache and no UNMAP. A 4 KiB write becomes an arena read-modify-write of its 256 KiB chunk. This is intentionally simple and slow.
- Arena `BudgetBytes` is a fixed physical bound for the arena file; Windows shared NTFS metadata and OS page cache are outside the measured file bound. Creation requires NTFS and a free-space reserve (max of 64 MiB or 1% of budget, plus 2 GiB).

### Mapping, journaling, durability, recovery

- `ArenaChunkStore` maps logical chunk index to physical arena slot and SHA-256. One slot is held back for copy-on-write. Reads verify the stored full-chunk hash.
- On write: persist chunk payload and flush; persist WAL body and flush; persist committed marker and flush; only then update in-memory map/sequence and acknowledge. Any storage exception faults the store until reopen/recovery.
- Checkpoints write the inactive map bank and clear inactive WAL epoch, flush both, then publish two redundant checksummed superblocks. Recovery selects the newest valid superblock, checks bank and record hashes, replays contiguous committed WAL frames, rejects corruption, and repairs the missing superblock copy without overwriting the only valid copy first.
- `Journal.cs` is the earlier append-only stream probe using framed CRC32 records; it truncates only an incomplete terminal frame and rejects complete malformed/corrupt records. Do not confuse it with the arena format.

### Writable cloud overlay (code behavior, not live success)

- `.cloud-base` binds a writable cache to volume GUID, budget, logical capacity and exact root receipt. `.pending` is used for crash-safe receipt advancement; mismatched binding fails closed. Reopen/resume is explicit.
- The cache holds dirty chunks locally and maintains a small 16-entry in-memory clean-chunk buffer. It never evicts dirty chunks before cloud publication. The writable dirty-slot limit is bounded; when full, writes signal sync and wait up to 90 seconds, then fail with dirty data retained.
- A background worker batches notifications with a 200 ms debounce. `SyncNowAsync` flushes local WAL, snapshots dirty chunks, uploads immutable chunk objects, uploads the merged root last, persists the new binding, then clears only dirty entries whose exact hash still matches the published snapshot. Failures retain dirty chunks and retry.
- Writable `FlushDurable()` does local durable flush and waits for `SyncNowAsync`; the intended contract is remote root verified before returning. It is not verified against live TeraBox yet.

## 6. TeraBox integration

- Provider dependency is pinned to `gulp79/rclone-extra@56bf13885494819bc801302ddf881279bdac7262`; build metadata and `dependencies.lock.json` record source hashes. Build uses an overlay file and does not edit the cached upstream tree. Standard Go build is a separate untagged protocol test.
- Sign-in runs in WebView2 under `%LOCALAPPDATA%\LocalDriveV2Research\SignInWebView`, with a named WebView profile. UI checks an allowlisted HTTPS TeraBox page and top-level access. Cookies are copied in memory with explicit origin/path scope; no credential is sent to an unverified host.
- The signed-in `/main` or `/disk` page may supply `window.jsToken`. It is passed to the local helper in memory only; it is not written to logs or command-line arguments. The UI must navigate to the files page before `Check my connection` when a transfer requires the page token. A `/login` token-page redirect is intentionally refused.
- `TeraBoxTransport` starts a Go helper process and exchanges bounded versioned frames on stdin/stdout. Helper policy restricts HTTPS origins/routes, cookie scope, response sizes, redirects and request counts. Readback requires exact path/size and full object length/hash before bytes are accepted. No delete API is exposed.
- Upload uses pinned V1 multipart operations with no overwrite for content-addressed objects. Test evidence distinguishes provider MD5/create success from independent SHA-256 readback.
- Failure diagnostics are sanitized: hostname/approved route/status/cookie-presence and numeric object metadata only; no cookie values, tokens, signed query, or opaque download path. Preserve the host allowlist and redirect validation.

## 7. Current provider blocker (fresh and old objects)

### Fresh disposable upload (do not repeat without a changed hypothesis)

Evidence: `.pi/research-cache/LDV2-ddb6247f7b/phase5-fresh-object-result.json`.

- Fresh run ID: `350548e348ab4870b22d3aa182d9b0c0`.
- Fresh volume ID: `135050f267ee4999b2deb7120f997b70`.
- Uploaded object key/path: `/LocalDriveV2Research/350548e348ab4870b22d3aa182d9b0c0/135050f267ee4999b2deb7120f997b70/dbfb61534b827db3a9f1e11e52b9ce5f7f5c819221dc56708b6ff52256987192-65536`.
- Upload create/MD5 passed. Read metadata matched exact numeric file ID `294144861274792` and size `65536`.
- Direct metadata download link host `dm-d.terabox.com` returned HTTP 403; no cookie was present for that delivery host, and no browser cookie was forwarded there.
- The V1 helper then called `/api/home/info` (HTTP 200, scoped cookie present) and `/api/download` (HTTP 200, scoped cookie present); the JSON API result was `errno 113`, so no validated signed link was issued and no bytes were read.

### Comparison with original V1 transport

- Pinned upstream `backend/terabox/terabox.go:705` `Object.Open` uses the metadata `DownloadLink` when present and GETs it. It only calls `apiDownloadLink` if no link exists; it does not retry that API after an HTTP 403 from an existing link.
- The V2 overlay first exercises this same pinned V1 `Object.Open` path, receives the HTTP 403, then narrowly invokes the pinned upstream `apiDownloadLink` method as a fallback. That API returned errno 113 for both the old Phase 4 root and the fresh uploaded object. Thus V1's normal path would stop at 403, while the V2 diagnostic fallback reached the provider API and exposed 113. This points to provider download/link issuance or entitlement/routing; no exact human-readable meaning for errno 113 is present in the pinned source.
- Old checkpoint receipt `3fb8ab05…` is not a prerequisite for development and must not be retried repeatedly. Its separate failure is recorded in `.pi/research-cache/LDV2-ddb6247f7b/cloud-writable-result.json` and `cloud-on-demand` artifacts. Investigate it as provider reliability separately, after the fresh-object path can be made to work.

Relevant code:

- V2 fallback: `prototypes/phase2/Provider/v1_login_overlay.go.txt:112-140` (`LocalDriveGet` / `apiDownloadLink`).
- Pinned original `Object.Open`: `.pi/research-cache/rclone-extra/rclone-extra-56bf13885494819bc801302ddf881279bdac7262/backend/terabox/terabox.go:705`.
- Pinned original signed-link implementation: same materialized tree `backend/terabox/api.go:429`.
- Helper HTTP policy/trace: `prototypes/phase2/Provider/put_v1.go:38` and `:150`; metadata lookup `prototypes/phase2/Provider/main.go:352`.
- C# surfaced failure text: `prototypes/phase2/LocalDriveV2.Core/Provider/TeraBoxTransport.cs:219-230`.

Do not weaken HTTPS, origin allowlists, scoped cookies, file-ID/size validation, response hash validation, or token handling. Do not delete remote test paths or claim an upload is a verified download.

## 8. Remaining Phase 5 requirements

Phase 5 is incomplete. After a fresh disposable cloud object has a successful independent full download and hash:

1. Publish a fresh checkpoint from the preserved previously verified local NTFS arena, or initialize a completely new disposable NTFS disk with verified device/partition identity. The user explicitly removed the old Phase 4 receipt as a prerequisite. Preserve all old arenas and receipts.
2. Use a fresh read-only cache and correct receipt/root binding; prove NTFS read-only mount, reads, full file SHA-256, safe dismount.
3. Mount that same checkpoint in writable mode with a fresh cache and exact binding; prove immediate local read-after-write.
4. Create a file through NTFS. Verify automatic chunk upload, root publication, receipt binding advancement and clean-cache reuse. Confirm cloud readback independently.
5. Use the specified 40 MiB cache pressure setup and write more than its capacity (previous harness target: 80 MiB unique data). Prove progress through automatic sync and reclamation; never evict unsynchronized dirty data.
6. Exercise writes while cache reaches its bound and verify bounded backpressure/error behavior without data loss.
7. Verify durable flush waits for remote publication, then lock/flush/dismount safely.
8. Remount the same checkpoint with an empty fresh cache and verify expected file bytes/SHA-256 and filesystem integrity.
9. Record actual object/root IDs, receipts, volume identity, hashes, bytes uploaded/downloaded, budget/allocation, sync/flush outcomes and safe dismount. No result is a pass until observed live.

A prior pressure runner and cache artifacts exist under ignored `.pi/research-cache`; inspect identities and binding before reuse. Old `writable-pressure-cache.cloud-base` is bound to receipt `8e6ab3c3…` and must not be forced to the Phase 4 root. `writable-cache.cloud-base` records Phase 4 receipt `3fb8ab05…`, budget 128 MiB and the 1 GiB volume, but is old state: use a fresh cache for a new checkpoint.

## 9. Phase 6 onward

Do not start Phase 6 until Phase 5 is live-pass and committed. Then measure before optimizing: all four chunk sizes; requested cache sizes 1, 2, 5 and 10 GiB; controlled latency/bandwidth/outage cases; cold/warm random and sequential reads/writes; CPU, memory, request counts, P50/P95/P99, cache hit/miss, dirty high-water, write amplification, physical allocation and sync/flush latency. Do not report estimates as measurements.

Before release, remaining work includes:

- independent Windows 10/11 filesystem semantics and security matrix;
- cross-boundary/multi-chunk requests, namespace/metadata durability, concurrency, cancellation and comprehensive filesystem behavior;
- kill/reboot/power-loss recovery at all local/cloud root commit boundaries;
- cache budgets on constrained disks, cloud quota/disconnection, retries/lost acknowledgments and sustainable dirty drain;
- fair comparison with a custom WinFsp adapter if still required by the accepted plan;
- Steam install, verify, legitimate launch/play, update, restart/remount and game/assets larger than cache, with no DRM/anti-cheat interference;
- licensing/ownership decision, WinSpd GPL-3.0 exception review, dependency/license audit, packaging, signing, install/uninstall/upgrade/rollback and dirty-data recovery.

Steam is installed but has not been launched in these experiments. No Steam install, verify, update, gameplay or compatibility claim exists. Keep V1 and all releases untouched.

## 10. Environment and privileges

- Recorded Windows 11 Pro build `10.0.26200` (from initial research); x64 Intel i5-8250U (4 cores/8 logical), ~19.89 GiB RAM. Initial D: free-space observation was ~44.8 GB and is stale; recheck before preallocating. No current free-space remeasurement was done for this handoff.
- .NET SDK `10.0.405` extracted at `D:\v2\.pi\research-cache\dotnet-10.0.405`; executable `dotnet.exe`. SDK is ignored/local, not a repository dependency.
- Go `1.27.4 windows/amd64`; Python `3.13.17`; Windows PowerShell `5.1`.
- WinSpd signed x64 version `1.0.20357` is installed; managed SDK DLL is in the installed or verified extracted WinSpd SDK. WebView2 NuGet `Microsoft.Web.WebView2 1.0.2903.40`; Edge WebView2 runtime present.
- WinSpd host/driver attach, formatting of a new disposable volume, and stop/dismount scripts require elevated PowerShell. Non-elevated rawdisk launch previously returned Win32 5. Keep Secure Boot and security settings unchanged.
- Run `Invoke-LocalNtfsCheck.ps1` only for a newly generated, identity-checked disposable test device; it may format that new device. It must not be used on an existing RAW volume or any personal disk. `Stop-LocalNtfsCheck.ps1` is the guarded safe stop path.

## 11. Known-good checkpoints and artifacts

### Git

- `a0a67cb`: Phase 1 research.
- `87dc687`: Phase 2 spec/plan.
- `e923052`: core/arena/provider scaffolding.
- `27496b4`: local WinSpd + NTFS mount.
- `7b30c2c`: local profiling and safe dismount tooling.
- `d849ef6`: checkpoint plumbing and binary I/O.
- `f78c8f4`: live restore/NTFS proof.
- `de5085d`: live on-demand read-only mounting implementation.
- `c84baa5`: writable overlay implementation checkpoint; code/local tests only.
- `ef49a27`, `f57bbf1`: reconnect and regional origin fixes.

All are local history on `v2/architecture-research`; do not rewrite or cherry-pick over V1/main.

### Local arenas and prior cloud evidence

Under `D:\v2\.pi\research-cache\LDV2-ddb6247f7b`:

- `arena\` and `restored-arena\` are prior local arena directories; preserve them. A `restored-arena.restore-*` staging directory also exists from an interrupted/failed attempt; inspect before any cleanup and preserve by default.
- `cloud-run.json`: run `b0d8eb8dfa6d414baff1f628a28b2d5d`, volume `ddb6247f7b3543339edb1e20f07f4978`, 1 GiB logical capacity. Existing NTFS report says the earlier virtual disk used F: and 128 MiB arena budget.
- `cloud-receipt.json`: prior root `3fb8ab05a632ca3961a67f5dc331d60001cc73ae1dd9512c6e218952d3230ee6`, length 2,124.
- `cloud-ntfs-verification.json`: successful restored-arena NTFS/hash/safe-dismount evidence.
- `cloud-on-demand-verification.json`: successful read-only mount/hash/safe-dismount evidence.
- `cloud-writable-result.json`: writable mount failed at “Expected accessible NTFS on the disposable volume”; writes/sync/dismount not run.
- `bad-cloud-volume-cleanup.json`: failed disposable virtual disk cleanup evidence. At the latest handoff capture there were zero disks matching this volume and no F: volume. Never format that former RAW device; use a newly identity-checked disposable device if needed.
- `winspd-ntfs-live.json`: local WinSpd/NTFS baseline report, 1 GiB logical, 128 MiB cache, 133,967,872 arena allocation, 1 MiB hash match.
- `phase5-fresh-object-result.json`: latest fresh object upload/readback failure.

The old Phase 4 manifest's HTTP 403/errno 113 is a separate provider issue, not a test prerequisite. Preserve it as evidence; do not repeatedly retry it.

## 12. Failed approaches and avoidable repeats

- Do not restart from old Phase 4 manifest retries. A fresh upload showed the same provider download failure; investigate the new-object path and pinned V1 API behavior first.
- Do not infer that successful multipart upload/MD5 means cloud download works. The independent readback is mandatory and currently fails.
- Do not treat the old wrong receipt as Phase 4. The 40 MiB pressure cache has `8e6ab3c3…` root binding; its associated session referenced another base. Never force it to `3fb8…` or reuse it as a clean cache.
- Do not format or reattach an existing RAW device. Previous elevated cleanup removed the test disk; create a new uniquely identified disposable disk if required.
- Earlier attempt to launch writable UI passed the probe DLL incorrectly as helper/argument and failed before pipe start. Correct shape is `dotnet.exe <probe.dll> <helper.exe> <mode> <arena/cache> <run> <volume> <logical> <budget> <receipt>` for cloud modes. Confirm process command line before relying on a pipe.
- A UI started on `/login` can verify top-level access but may lack the page token needed by the V1 upload flow. Navigate to the approved signed-in `/main` or `/disk` page before connecting; token stays in memory. A redirect to `/login` is correctly refused.
- Failed cloud arena startup can disable UI controls; do not assume the active process can reconnect. Inspect the current PID/status and whether its helper transport is alive before launching another process.
- `cloud-writable-result` RAW failure is a volume state problem; it does not prove an arena engine defect. No storage-engine change is justified by it.
- Do not run the full 154-assertion or offline suites repeatedly without a code change/hypothesis. Do not start Phase 6 or optimize until Stage 5 passes.

## Handoff completion criteria

The next agent should first confirm branch/status and keep all historical arenas/receipts. Then resolve fresh-object download using the exact V1 comparison above. Continue Phase 5 only after a fresh disposable upload is independently downloaded and SHA-256 verified. If the same signed-link `errno 113` persists, stop and report the provider boundary with the new trace; do not weaken transport security or claim Stage 5 completion.
