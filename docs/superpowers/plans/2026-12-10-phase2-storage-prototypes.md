# Phase 2 Storage Prototypes Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build, fault-test, mount and compare persistent bounded-storage WinSpd/NTFS and custom WinFsp prototypes, then attempt live TeraBox and Steam workflows without changing or releasing V1.

**Architecture:** A single persistent transactional chunk store owns physical allocation, WAL/recovery, immutable chunk upload and ownership. Two thin Windows adapters use it; a local fault-injection transport and a pinned rclone-extra-backed TeraBox helper provide comparable object operations without Rclone VFS caching. Prove durability and bounds before mounted/game tests.

**Tech Stack:** C#/.NET 10 Windows console projects; pinned upstream WinSpd/WinFsp managed bindings; Go 1.27.x for a persistent provider helper if backend inspection confirms the proposed library integration; Python/PowerShell for existing probes, safe device orchestration and telemetry. No paid dependency or commercial license.

**Spec:** [`../specs/2026-12-10-phase2-storage-prototypes.md`](../specs/2026-12-10-phase2-storage-prototypes.md). Read it and [`../../research/PHASE2-PREFLIGHT.md`](../../research/PHASE2-PREFLIGHT.md) before coding. **Awaiting plan review/approval; unchecked steps have not run.**

## Global Constraints

- Stay on `v2/architecture-research`; preserve stable source/version/packages/installers/workflows; no push, release or main modification.
- Chunk sizes exactly `262144`, `1048576`, `4194304`, `16777216` bytes. Sparse logical volume initially 32 GiB, later at least 150 GiB; never allocate/download the logical volume locally.
- Proposed hard bound: `A <= B`, where A sums allocated bytes of all engine-owned runtime files and B is the configured cache budget. Require initial free space >= `B + max(64 MiB, ceil(B/100)) + 2 GiB`; the extra reserve is outside B and is not a guarantee about shared Windows MFT/USN growth. Owner approval of this interpretation remains required. No unbounded temp files, buffers, logs or journals.
- No dirty eviction until both payload and recoverable remote metadata are committed for that version; all data verified with SHA-256.
- Local durable write/flush is separate from remote-complete sync. Correct barrier and discard ordering; bounded/cancellable backpressure; no silent zeros for missing referenced data.
- One provisioned writer device per volume; reject duplicate writers across cache paths/sessions; no unsafe distributed lease claims or automatic takeover.
- GPL-3.0 preferred, no root license until rights/dependencies reviewed and owner approval recorded; no paid commercial fallback.
- Parent handles credentials and privileged/device/cloud/Steam actions. Coding children use only isolated local/fake providers. No secrets in child prompts, Git or test output.
- Signed driver/install check and exact disposable-device confirmation precede installation/formatting. Never disable Secure Boot, Memory Integrity, antivirus, DRM or anti-cheat.
- Continue from implementation through runnable verification. A blocked lane does not prevent independent safe tests; blocked is never pass.
- At most two children at once and five launches for this task; one repository writer at a time. No child delegation.

## Review Focus

1. Crash while reusing a slot/WAL/checkpoint: no acknowledged transaction can become a mixed generation or point to recycled data. Pin with Task 3 fault matrix.
2. Dirty-full cache during metadata flush/UNMAP: no deadlock or unbounded allocation; leave recovery/commit progress resources. Pin with Tasks 2–4 saturation tests.
3. Same volume through different cache paths/sessions and stale remote listings: reject the second writer and refuse uncertain commit ancestry/freshness. Pin with Tasks 2–4 ownership/root tests.
4. Mount exposes the wrong device or an existing NTFS volume: never format it, even if it is RAW or has the expected disk number. Pin with Task 5 dry-run adversarial identity fixtures.
5. Huge/malformed provider responses and token-bearing error messages: abort within reserved bytes and redact secrets while preserving status/latency evidence. Pin with Task 4 protocol/HTTP fixtures.

---

## File map and shared interfaces

Create under `prototypes/phase2/`:

| Path | Responsibility |
|---|---|
| `LocalDriveV2.Core/LocalDriveV2.Core.csproj` | Dependency-light core library |
| `LocalDriveV2.Core/StoreContracts.cs` | Shared immutable options/mutations/receipts/errors |
| `LocalDriveV2.Core/BoundedArena.cs` | Fixed-capacity storage layout, reservation and allocation accounting |
| `LocalDriveV2.Core/Journal.cs` | Checksummed WAL, dual checkpoints/superblocks, replay |
| `LocalDriveV2.Core/ChunkStore.cs` | Sparse stream and metadata transactions, versioning, eviction, backpressure |
| `LocalDriveV2.Core/WriterAuthority.cs` | Private owner key, interprocess exclusion, signed commit ancestry/freshness |
| `LocalDriveV2.Core/ObjectTransport.cs` | Object transport interface and local fault-injectable implementation |
| `LocalDriveV2.Core/TeraBoxTransport.cs` | Bounded persistent helper protocol and metrics |
| `Provider/` | Go module, pinned backend integration, bounded protocol and HTTP accounting |
| `LocalDriveV2.WinSpd/` | Console project, `Program.cs`, `ChunkDisk.cs` |
| `LocalDriveV2.WinFsp/` | Console project, `Program.cs`, `ChunkFileSystem.cs`, `NamespaceStore.cs` |
| `LocalDriveV2.Tests/` | Dependency-free console test runner, core/fault/provider/adapter test files |
| `tools/Preflight.ps1`, `tools/Prepare-PrototypeDisk.ps1` | Read-only checks and exact-target gated device setup |
| `tools/Run-Matrix.ps1`, `tools/Measure-Run.ps1` | Tests, deterministic seeds, resource samples and JSON/CSV evidence |
| `README.md`, `THIRD_PARTY_NOTICES.md`, `dependencies.lock.json` | Reproduction/safety, attribution, exact dependency hashes/pins |

Existing file edits: add only prototype compile exclusion to `LocalDrive.csproj`; extend `.gitignore` for generated output; extend `prototypes/fs_probe.py` where shared mounted coverage genuinely needs it while preserving Phase 1 defaults/tests. Do not scatter probe classes into the application namespace. Reference exact upstream bindings from a validated SDK installation or verified ignored dependency directory; if source is copied, retain its headers and license/source provenance.

Core interface to freeze before adapter work (C# names/types; all asynchronous methods take `CancellationToken`):

- `ChunkStore.OpenAsync(StoreOptions options, IObjectTransport transport, CancellationToken ct) -> Task<ChunkStore>`: validates arena/layout/authority, replays journal, refuses competing writer or inconsistent root.
- `ReadAsync(Guid streamId, long offset, Memory<byte> target, CancellationToken ct) -> ValueTask<int>`: checked bounds, EOF-short read; explicit holes return zeros; missing/corrupt referenced chunks throw `StoreIntegrityException`.
- `CommitAsync(StoreTransaction transaction, CancellationToken ct) -> Task<ulong>`: under the admission gate reserve the entire bounded request and assign a monotonic sequence, or make no mutation. Honor cancellation before admission; afterward complete with durable success or an explicit storage failure, never a misleading no-write cancellation. Durable commit sequence on success. Mutation records: `WriteExtent(Guid,long,ReadOnlyMemory<byte>)`, `ResizeStream(Guid,long)`, `DiscardExtent(Guid,long,long)`, `PutMetadata(string,ReadOnlyMemory<byte>)`, `DeleteMetadata(string)`.
- `GetLength(Guid streamId) -> long`, `ReadMetadata(string key) -> byte[]?`, `EnumerateMetadata(string prefix) -> IEnumerable<KeyValuePair<string,byte[]>>`: stable committed snapshots; metadata key/value sizes bounded in options/layout.
- `FlushLocalAsync(CancellationToken ct) -> Task<ulong>`: insert a barrier under the admission gate, capture cutoff C and wait for all admitted operations <=C; no required remote wait. Cancellation before barrier admission only; later writes are not covered by this result.
- `SyncRemoteAsync(CancellationToken ct) -> Task<SyncReceipt>`: capture a cutoff under the same gate, retain that immutable snapshot and serialize root publications. Receipt contains volume ID, owner ID, sequence, parent/root digest and verification status. Persist exact signed-root intent bytes before publication; finalize local store plus authority receipt before eviction. Cancellation of the network wait leaves a recoverable intent. Cloud-only reopen requires the supplied trusted receipt and is read-only; no latest-root discovery from listings.
- `GetMetrics() -> StoreMetrics`, `DisposeAsync()`: shutdown preserves dirty data; does not silently force discard.
- `IObjectTransport.PutImmutableAsync(string key, ReadOnlyMemory<byte> data, CancellationToken ct) -> Task` and `ReadRangeAsync(string key,long offset,Memory<byte> target,CancellationToken ct) -> ValueTask<int>`; `DeleteUnreferencedAsync(string key,CancellationToken ct) -> Task` only for proven unreferenced run-owned objects. Metadata objects use the same bounded content-addressed interface; no whole-account list/clear method.
- Errors: `StoreCapacityException`, `StoreIntegrityException`, `WriterConflictException`; cancellation remains `OperationCanceledException`. Adapter-specific error/SCSI mappings are tested, never a blanket success.

A `StoreTransaction` is an immutable list of mutation records, with maximum request payload 1 MiB for adapters and explicit resource reservation. StoreOptions includes chunk bytes, logical limits, cache budget, bounded metadata dimensions and timeouts; persisted format choices cannot be changed at reopen. Workspaces must cover operations that touch more than one chunk.

## Task 1 — prerequisites, licensing ledger and exact release authentication

**Files:** `tools/Preflight.ps1`, `dependencies.lock.json`, `THIRD_PARTY_NOTICES.md`; `docs/research/phase2/{PREFLIGHT,LICENSING,AUTHENTICATION}.md`; prototype project files/build exclusion only after approval.

**Produces:** validated dependency paths/pins, explicit readiness/blocker records, attribution text, verified core/adapters build scaffold. No automatic driver install.

- [ ] Add preflight fixture checks: absent SDK => blocked build; access-denied Secure Boot => unknown, not false; valid MSI with unchecked driver => not driver-approved; unsigned/mismatched dependency => reject.
- [ ] Run those checks before the implementation and show failures for missing logic; then implement machine-readable preflight with independent status for SDK, Go, driver/catalog, OS and privileges.
- [ ] Use existing Go 1.27.4. If approved, obtain an official .NET 10 SDK into an isolated tool directory or approved system installation, validate Microsoft's published digest/signature, record license/version. Do not change system-wide SDK settings unnecessarily.
- [ ] Inspect exact WinSpd `v1.0B1` and WinFsp `v2.2` source/release pins and bindings; compile minimal callback hosts without mounting. Inspect driver/catalog chain, Code Integrity policy and installed Windows compatibility. User approves UAC/install and any reboot separately. If policy rejects driver, mark A blocked and continue core/B.
- [ ] Create the gate artifact `docs/research/phase2/LICENSING.md`: separate ownership authority, imported-file provenance, transitive license compatibility and GPL-identifier statuses. Record explicit owner confirmation and scope; Git names are not approval. Compare Go modules/.NET/bindings and WebView2 SDK/runtime, verify attribution and `--about`. Approved private builds may use authorized project code and independently permitted upstream sources with notices; exclude unresolved-provenance files. No root license, legacy-header relicensing or redistribution until cleared.
- [ ] Reproduce exact-tag auth search from preflight; pin all six commits. For exact stable/beta runtime verification, obtain hash/provenance-verified matching engines/apps in separate scratch directories and exercise no-auth/wrong-auth/correct-auth plus binding checks without mounting TeraBox or using the real profile. If full exact-app isolation cannot be established, retain source-confirmed/runtime-unverified labels.
- [ ] Verify: `powershell -NoProfile -File prototypes/phase2/tools/Preflight.ps1 -Output docs/research/phase2/results/preflight.json`; `dotnet build prototypes/phase2/LocalDriveV2.Tests/LocalDriveV2.Tests.csproj -c Release`; compare V1 application Compile item set before/after exclusion; `git diff --check`. A blocked prerequisite is recorded, not accepted as build success.
- [ ] Commit only reviewed scaffold/preflight/ledger changes on the research branch; no root LICENSE without ownership clearance.

## Task 2 — bounded arena, transactional streams and ownership

**Files:** Core contracts/arena/store/authority/local transport; `LocalDriveV2.Tests/CoreTests.cs`.

**Consumes:** Task 1 pins and project scaffold. **Produces:** frozen interface above; local-provider functional persistent byte streams and namespace metadata storage.

- [ ] Write failing cases: `Sparse150GiBDoesNotReserveVolume`, `AllocatedFilesNeverExceedBudget`, `DirtyCacheFullPreservesBytes`, `TwoChunkWriteReservesBeforeMutation`, `CancelFullCacheLeavesNoPartialWrite`, `SecondProcessDifferentCacheDenied`, `ReopenChangedChunkSizeDenied`. Run each against the empty implementation and retain the expected failures.
- [ ] Implement fixed arena layout/reservation and sparse mappings. Compute two WAL segments, two checkpoints, superblocks and workspaces before creation; test 1 GiB at every chunk size. Enumerate/charge every arena/sidecar/authority/helper/log allocation to A; both reservation proof and independent checks require A<=B. Report shared-volume deltas separately, not as this assertion. Test a sidecar placed outside the cache directory and reject undeclared runtime files.
- [ ] Implement copy-on-write versions and atomic stream+metadata transactions, local durable acknowledgment, bounded clean eviction and backpressure. Do not wait for upload while holding a lock required by the uploader.
- [ ] Implement the spec's fixed enrollment path, DPAPI authority, canonical cache path/file identity and explicit-DACL global mutex name derived from canonical namespace+volume ID. Never fall back to a session-local lock. Test copied-cache rejection, abandoned-mutex replay, cross-session/global-lock denial and missing enrollment; only OS lock release permits restart. Writable import without the enrolled owner is refused; remote credentials alone are not writer authority.
- [ ] Verify: `dotnet run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite core --chunks 262144,1048576,4194304,16777216 --json docs/research/phase2/results/core.json`. Expected: all assertions pass, allocator high-water and independently observed allocations <= configured bound; no huge logical-disk allocation.
- [ ] Parent strong-review gate: inspect capacity proof, transaction interface, ownership scope and error behavior before adapters depend on it. Commit core milestone only with measured evidence.

## Task 3 — WAL, atomic checkpoints, discard and fresh-process recovery

**Files:** `Journal.cs`, store/authority integration; `LocalDriveV2.Tests/{RecoveryTests,CrashChild}.cs`.

**Consumes:** Task 2 store. **Produces:** durable replay and documented local/remote barrier semantics.

- [ ] Write failing deterministic fault cases at payload write/flush, WAL append/commit/flush, checkpoint write/flush, superblock publish, slot reclamation and WAL wrap. Include torn/corrupt records and repeated recovery. Expected state is the last valid committed prefix; never mixed old/new bytes or clean-but-unrecoverable data.
- [ ] Implement the spec's two-segment WAL handover exactly: drain cutoff C, flush inactive checkpoint and new epoch header, publish/flush first then second superblock, and only then retire old checkpoint/WAL. Pin every live recovery/snapshot/upload/dirty-slot reference. Test crash/torn write before and after each barrier and after old-space reuse; no fallback to retired recovery generations. FlushFileBuffers-equivalent barriers are real; mocking is labeled separately.
- [ ] Add `WriteFlushKillReopen`, `TrimThenStaleUploadDoesNotResurrect`, `PartialTrimPreservesNeighbors`, `FullDirtyCacheFlushMakesProgress`, `MetadataAndDataCommitTogether`, `MissingReferencedChunkFailsClosed`, `ConcurrentFlushCapturesAdmissionCutoff`, `CancelBeforeAdmissionHasNoEffect`, `CancelAfterAdmissionDoesNotUndoCommit`, and `WalReusePreservesAcknowledgedPrefix`. A fresh child process writes an external acknowledgment oracle; kill only that owned child and reopen independently. Unacknowledged operations may have committed; never demand rollback of a durable transaction solely because its reply was lost.
- [ ] Verify: `dotnet run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite recovery --chunks 262144,1048576,4194304,16777216 --json docs/research/phase2/results/recovery.json`. Run all fault points and seeds, check payload/namespace hashes and physical budget during recovery.
- [ ] Run isolated VM hard-reset tests if an approved VM exists; otherwise label power-loss/system-crash validation blocked. Never force-reset the user's host.
- [ ] Parent review of replay/ordering proof; commit durable-store milestone. Failure here blocks writable cloud/game tests, not further diagnosis.

## Task 4 — bounded TeraBox transport, publication and live provider experiments

**Files:** `Provider/`, `TeraBoxTransport.cs`, `ObjectTransport.cs`; `LocalDriveV2.Tests/ProviderTests.cs`; `docs/research/phase2/PROVIDER.md`.

**Consumes:** immutable object interface and sync receipts. **Produces:** local/fault transport and real TeraBox transport with identical semantics, raw secret-free metrics and explicit capability findings.

- [ ] Test fixtures first: ignored Range returning large 200; incorrect Content-Range; short/overlong body; 401/403/429/Retry-After; malformed/oversized protocol frames; cancellation; duplicate upload; lost final response; stale root/foreign signature/conflicting ancestry. Assert bounded buffers/retries and no dirty eviction before recoverable root verification.
- [ ] Implement one persistent helper using the exact pinned provider backend, bounded request/response framing and credential-safe initialization; instrument actual HTTP requests, retries, payload/wire bytes where measurable, TTFB and completion latency. Verify helper cancellation cannot strand the core transaction lock. No VFS mount or hidden disk cache.
- [ ] Implement immutable chunk/pages and the exact signed-root intent protocol from the spec. Persist intent before root upload; retry the same canonical bytes/key on lost responses; after verification durably finalize store and enrollment receipts before cleaning. Test interrupted receipt handover, two valid divergent descendants, stale copied cache and cancellation concurrent with later writes. Cache-empty cloud-only reads require a supplied trusted receipt/fingerprint and remain read-only; lost anchors and multi-device writable takeover are unsupported.
- [ ] Verify: `go test ./...` from `prototypes/phase2/Provider`; `dotnet run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite provider --json docs/research/phase2/results/provider-fixtures.json`.
- [ ] Parent authenticates locally and creates only the run-owned TeraBox namespace. With <=512 MiB initial payload traffic, run all four sizes, concurrency 1/2/4, byte-equivalent range cases, checksum readback, upload interruption and retry/commit visibility. Stop/back off on provider restrictions; don't stress the account into a throttle merely to claim a throttling test. Record whether any real throttle was observed versus simulated.
- [ ] Verify live command: `dotnet run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite terabox-live --run-manifest <private-run-manifest> --json docs/research/phase2/results/terabox-live.json`. Authentication data must never be written into the result or passed as command-line values. No success claim if login/session/provider terms block the test.
- [ ] Commit source plus sanitized actual results; never credentials, endpoint tokens, cloud file names outside the generated namespace or cached user data.

## Task 5 — Prototype A: WinSpd native NTFS

**Files:** `LocalDriveV2.WinSpd/{Program,ChunkDisk}.cs`, project; `tools/Prepare-PrototypeDisk.ps1`; `LocalDriveV2.Tests/BlockAdapterTests.cs`.

**Consumes:** durable shared core and transport. **Produces:** a real WinSpd disk backed by the store, NTFS-formatted only after target validation.

- [ ] Write callback tests: LBA overflow/out-of-bounds/unaligned input; max transfer; ordered flush flags; errors mapped to SCSI status; partial/full UNMAP and stale completion; read after local durable write. Trace upstream SCSI-to-callback semantics before defining expected FUA behavior.
- [ ] Implement `ChunkDisk : Spd.StorageUnitBase` `Read`, `Write`, `Flush`, `Unmap`; host GUID/ProductId/512-byte sectors/1 MiB maximum transfer. Never allocate a flat local disk image equal to virtual capacity.
- [ ] Implement the spec's full identity manifest and typed run-ID/digest confirmation, valid for at most 60 seconds. Fixtures reject wrong GUID/path/PnP/UniqueId/capacity/product/PID+start-time, ambiguous match, existing partition, boot/system status, expiry and any post-confirmation change. Retain the same device-instance handle; revalidate before each destructive operation; bind new partition/volume GUID and extents to it. Number-only commands and re-enumeration without instance retention are insufficient. If tooling cannot meet this, report automatic formatting blocked and request separately confirmed human action.
- [ ] Verify local callbacks and safeguards: `dotnet run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite block-adapter --json docs/research/phase2/results/block-adapter.json`; `powershell -NoProfile -File prototypes/phase2/tools/Prepare-PrototypeDisk.ps1 -Manifest <private-run-manifest> -WhatIf`.
- [ ] After driver/security and target approvals, mount 32 GiB with 1 GiB cache, initialize only that new device, format NTFS, run original and extended filesystem suites for every chunk size. Repeat with TeraBox if Task 4 passed; force-kill only owned engine for recovery, then independently remount/hash-check and run filesystem consistency checks on the disposable volume.
- [ ] Record A's actual mount/driver/NTFS/barrier/trim/performance results. Blocked driver or missing approval is `blocked`, not a VHD substitute. Commit adapter and safe tooling.

## Task 6 — Prototype B: custom WinFsp filesystem

**Files:** `LocalDriveV2.WinFsp/{Program,ChunkFileSystem,NamespaceStore}.cs`, project; `LocalDriveV2.Tests/FileAdapterTests.cs`.

**Consumes:** exactly the same core interface/format rules, separate volume/namespace. **Produces:** native custom WinFsp mount, not Rclone.

- [ ] Write failing tests for zero-byte files, create/delete, allocation!=EOF, truncate/reextend zeroing, atomic metadata+data, enumeration, rename/replace with open handles, cleanup vs close, delete-on-close, Unicode/case, security descriptors and forbidden traversal/device names. Test recovery after each namespace transition.
- [ ] Implement persistent IDs/namespace/security descriptors through core transactions; couple file length and writes atomically. Implement the required native callbacks; map unsupported operations and capacity/integrity failures honestly.
- [ ] Verify callback-level tests: `dotnet run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite file-adapter --json docs/research/phase2/results/file-adapter.json`.
- [ ] Mount on a new unused drive letter with current-user/SYSTEM ACL, run original/extended filesystem suite including actual mmap/executable section loading/locks/concurrent handles and each chunk size. Repeat provider-backed and crash/reopen cases if Task 4 is ready. Reject concurrent writable mount of the same volume.
- [ ] Record B results and explicit unsupported features; don't equate callback-unit tests with mounted behavior. Commit only after runnable tests or explicit recorded host blockers.

## Task 7 — comparable measurement matrix and Steam attempt

**Files:** `tools/{Run-Matrix,Measure-Run}.ps1`, extended `prototypes/fs_probe.py`; `docs/research/phase2/{BENCHMARKS,COMPATIBILITY}.md`, raw `results/`.

**Consumes:** each adapter that passed correctness, provider readiness and safe run manifests. **Produces:** actual comparative evidence, including failures and not-run cases.

- [ ] Add telemetry checks against a known child process/allocation fixture; verify CPU denominator, working/private memory fields, allocation units and latency percentiles. Counter unavailable => unknown, never zero.
- [ ] Run deterministic byte-range traces with equal payload per chunk size, three repetitions, cold/warm separation. Capture random/sequential reads/writes, local durable and remote sync latency, P50/P95/P99, request counts, amplification, dirty queue/backpressure, allocated-byte high-water, peak RAM, CPU, network. Record backend-fixture storage separately from cache; do not disguise a local replica as cloud.
- [ ] Baselines: native NTFS and exact-source/release-identified V1; compare all four chunks on A/B. Begin 1 GiB cache; expand 2/5/10 GiB only with safe free-space reserve. Use isolated provider/network fault fixtures for deterministic slow upload/outage; label actual TeraBox conditions separately. No unapproved host-wide network changes or filling the system disk to simulate exhaustion.
- [ ] Verify: `powershell -NoProfile -File prototypes/phase2/tools/Run-Matrix.ps1 -Manifest <private-run-manifest> -Output docs/research/phase2/results`. Exit nonzero on failed required cases; JSON preserves blocked/skipped reasons.
- [ ] Parent selects a legitimate small free Steam title available to the signed-in account (no purchase), records AppID/build/size and declared download limit, creates a new library through Steam on 32 GiB / 1 GiB cache. Attempt install, verify, launch/play, safe restart and relaunch on each passing adapter. Request human login/GUI/play input when needed. Capture sanitized Steam errors; don't repeatedly retry a known corruption.
- [ ] Measure install/verify/startup/loading and frame-time/FPS only when actual gameplay instrumentation is available; otherwise record those metrics unmeasured. A real update is tested only if available. Keep installer success, actual gameplay and restart integrity separate.
- [ ] Archive raw results without overwriting prior runs. Cleanup only owned scratch/device/cloud artifacts, and retain dirty stores for failure analysis until their state is resolved. No “force cleanup” that loses uncommitted data.

## Task 8 — independent review, fixes and recommendation

**Files:** review output, `docs/research/phase2/{REPORT,SECURITY,COMPATIBILITY}.md`; affected prototype/test files for accepted fixes only.

- [ ] Strong reviewer inspects all core/provider/adapter code, source-license ledger, exact-tag auth distinction, fault matrix, disk safety and raw evidence. Trace every reported pass to a real command/result; audit untested failure paths, not only diffs.
- [ ] Parent verifies findings, fixes confirmed defects with regression tests, and reruns every affected suite/mounted case. If a required dependency, approval or safe runtime remains unavailable, preserve source/evidence and report the precise blocker instead of claiming success.
- [ ] Compare A and B against the same correctness/durability/resource criteria. Recommend only based on executed evidence; do not declare an unmounted adapter the winner or a Steam install proof of gameplay.
- [ ] Verify V1 application source/behavior isolation and build where toolchain is available; `git diff --check`; no unexpected tracked dependencies, credentials or generated cache contents. Update memory and commit research artifacts locally, never publish/push.

## Lower-tier execution and review routing

The parent remains the planner/integrator/safety authority. “Lower models” means explicit child routing; it does not silently change the parent session model.

1. **Plan builder-check:** one read-only worker, `openai-codex/gpt-5.6-luna:medium`, no repository writes or live operations.
2. **Core implementation:** one worker, same lower-tier model, Tasks 1–3, fake/local provider only; parent reviews storage invariants before continuing.
3. **Adapters/provider implementation:** one worker, same lower-tier model, Tasks 4–6, shared-core contract fixed; implements both adapters sequentially to avoid divergent core edits. Parent alone runs credentialed/privileged steps.
4. **Verification:** test-runner, `openai-codex/gpt-5.6-terra:medium`, Task 7 checks permitted by the parent; no source edits. May run alongside read-only review if their fixtures/measurements do not interfere; otherwise sequential.
5. **Independent review:** reviewer, `openai-codex/gpt-6-astra:high`, Task 8, fresh context, read-only. Parent handles accepted fixes and reruns without exceeding five child launches.

Use one dependent async execution workflow for steps 2–5 after plan approval. One writer per cwd; the parent does not edit while a writing child is active. No separate per-file subagents, no external CLI tool-bridge workaround and no children delegating. Retain explicit verification output references. On launch/tool failure stop that lane, report state, and retry the same route at most once within the launch cap; do not fall back silently.

## Plan review checklist

- [x] Both selected adapters depend on one concrete core interface, not separate implementations.
- [x] All four chunk sizes appear in correctness, crash and mounted/measurement matrices.
- [x] Allocation, WAL, atomic metadata, checksums, recovery, backpressure, writer protection and TRIM have owning tasks and tests.
- [x] Licensing/ownership, driver load/Secure Boot, exact release auth and live credentials are explicit evidence gates.
- [x] Real provider tests precede provider-backed filesystem tests; filesystem tests precede Steam.
- [x] Execution includes testing and review, not only code generation; partial/blocking outcomes remain visible.
- [x] Model routing respects five launches/two concurrent children; parent handles privileged and credentialed operations.
- [ ] Human review confirms design/plan and external-action scope; ownership confirmation is separately required before licensing.
- [x] Builder-check feedback incorporated: physical-bound proposal, dual-WAL reclaim protocol, anchored remote publication, admission/barrier cutoffs, explicit enrollment/global lock, identity-bound format confirmation and licensing gate artifact. These clarifications are reviewed proposals, not validated implementations.
