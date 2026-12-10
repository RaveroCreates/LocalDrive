# LocalDrive V2 gaming drive — initial architecture findings

Research date: 2026-12-10. **Research checkpoint, not an approved production design or compatibility claim.**

## Decision summary

1. **Keep V1 unchanged.** Work is on `v2/architecture-research`, based on main `d8f37e5`; stable `v1.4.1` is `558ef87`. No production source, packaging or workflow changes.
2. **Do not build V2 as another collection of Rclone mount flags.** The current VFS cache is not a strict quota. A local-backend experiment actually exceeded an 8 MiB target with a held-open 16 MiB file, after three eviction intervals.
3. **Investigate a bounded, persistent chunk store separately from the Windows adapter.** TeraBox's pinned implementation uploads complete objects, rejects empty objects, and enforces a 4 GiB non-premium object limit. Independent immutable chunks plus transactional metadata are a plausible response, not yet a proven TeraBox filesystem.
4. **Leading next compatibility prototype: native NTFS over a user-mode block device such as WinSpd.** Native NTFS is attractive for allocation, manifests, mapped files, locks and namespace operations. This recommendation is a hypothesis based on API shape and the native baseline, **not a benchmark win for an unbuilt block device**. Compare it with a minimal native-API WinFsp adapter before selecting production architecture.
5. **No final architecture selection yet.** WinSpd signing/distribution/licensing, TeraBox durability and latency, persistent recovery, and actual Steam gameplay are unresolved gates. If those gates fail, do not advertise universal gaming support.

## Evidence levels

- **Measured here:** [raw results](results/), [benchmark interpretation](BENCHMARKS.md), scripts under [`prototypes/`](../../prototypes/).
- **Source-confirmed:** code and official documentation cited below. Source behavior is not proof of remote service guarantees.
- **Hypothesis/proposal:** architecture and scheduling recommendations below; not implemented.
- **Unknown:** no data. Never substitute a mount, cache hit or successful install for gameplay.

Two delegated research lanes failed because their configured web tools were unavailable (`web_search`, `fetch_content`, `get_search_content`, `source_check`). Their output was not accepted as evidence. The parent inspected primary sources directly; no independent expert review was completed.

## Existing branches and Steam history

All seven remote topic branches were inventoried and their changes relative to `v1.4.1` inspected, plus main, all local tags, GitHub release metadata and issue #1. These are **recorded experiments**, not confirmed user-environment root causes:

| Ref / tip | Relevant change | What it does not prove |
|---|---|---|
| `main` / `d8f37e5` | WPF/.NET 10 UI; Rclone `full` VFS; WinFsp; TeraBox session via DPAPI; stable version 1.4.1 | Hard cache quota or Steam support |
| `diagnostics/fuse-truncate-trace` / `3b01795` | Opt-in redacted truncate/open failure trace; last 200 events | No actual failing trace is attached in the inspected issue/release evidence |
| `fix/steam-drive-permissions` / `84ef4d8` | Current-user + SYSTEM security descriptor; allocation/random-write/flush/rename probe | Cross-token visibility or backend persistence |
| `release/1.4.2-beta.1` / `bf46d6b` | Optional Steam ACL mode; avoid elevated app launch | End-to-end install |
| `release/1.4.2-beta.2` / `9286b70` | Steam mode enabled by default | A verified fix |
| `release/1.4.2-beta.3` / `8f8622a` | Safe exit, explicit force-stop retaining cache, scoped uninstall | Durable recovery after force-stop or power failure |
| `release/1.4.2-beta.4` / `6348521` | WinFsp 2.2, `AddWriteEaAccess`, cache resize probe, allocation smoke test | TeraBox allocation or Steam compatibility |
| `release/1.4.2-beta.5` / `590cf52` | 10-minute closed-file writeback, 30-minute directory cache, Sync now, 112 staged file hashes | Provider rename, empty-file persistence, whole-install atomicity or gameplay |

Primary project evidence: [issue #1](https://github.com/RaveroCreates/LocalDrive/issues/1), [beta.5 changelog](https://github.com/RaveroCreates/LocalDrive/blob/590cf52/CHANGELOG.md), [beta.5 allocation/staging script](https://github.com/RaveroCreates/LocalDrive/blob/590cf52/Test-WindowsAllocation.ps1), [release notes](https://github.com/RaveroCreates/LocalDrive/releases/tag/v1.4.2-beta.5). The issue had no comments at inspection. Release notes explicitly say Steam and cloud uploads remain unverified. Historical CI gating code is not a test result rerun here. The installed app's sanitized `connection-status.json` records `connected-read-write` with no failure; the expected allocation, FUSE trace and mount-failure diagnostic files were absent. That earlier connection status is not a Steam or current-session test result.

### Failure mechanisms to separate

- **Preallocation denied:** distinguish `FileAllocationInfo`, EOF/truncate, write-EA access, ACL/service identity, local cache resize, quota and remote limits. Preserve exact NTSTATUS/Win32 code, caller token and operation. Beta ACL/EA changes are plausible candidates, not proof of the original cause.
- **Staged validation/rename:** the Windows namespace must expose one consistent committed state while upload is asynchronous. Delaying upload by ten minutes merely changes race timing and increases dirty space; it is not a transaction protocol. Local-backend 112-file tests do not exercise TeraBox moves.
- **App manifests:** test create/write/flush/temp-to-final replacement, replacement while readers hold handles, directory durability, remount and interrupted update. Our prototype tests the resulting content, not all atomicity/power-loss guarantees.
- **Empty files:** confirmed backend limitation, independent of permissions. Encode empty files in filesystem metadata (or NTFS metadata for a block device); never depend on uploading a zero-byte TeraBox object. This requires a V2 storage format, not a silent V1 format change.
- **Inconsistent semantics:** local cache success, remote publication and application-visible durability are separate events. Returning success from flush while required data/root is not recoverable can corrupt a filesystem. Likewise, successful sparse EOF growth is not proof of reserved storage.

## Architecture comparison

| Approach | Strength | Main risk for this request | Current disposition |
|---|---|---|---|
| Rclone + WinFsp `full` VFS | Existing integration, on-demand ranges, Windows mount, minimal migration | Whole-file writeback after close; open-file eviction restriction; soft quota; backend semantics leak through | Retain V1 and comparison baseline; fails strict-budget requirement as configured |
| Native WinFsp filesystem + owned chunk store | File/process-aware priorities, metadata-only rename/empty files; existing installed signed driver; no need to reimplement kernel driver | Must implement/test Windows namespace, security descriptors, cleanup vs close, allocation vs EOF, sharing, paging/flush and recovery | Serious competing adapter prototype; not implemented |
| WinSpd/user-mode block device + native NTFS + chunk store | NTFS supplies file semantics; small device interface (read/write/flush/unmap); ordinary files and manifests live inside NTFS | Sector atomicity, flush/FUA ordering, journal pressure, dirty-map recovery, cloud stalls can affect whole volume; file-aware prefetch harder; driver/license gates | Leading *next spike*, conditional; not mounted or benchmarked |
| Dynamic VHD/VHDX using Windows Virtual Disk APIs | Native NTFS above a supported virtual disk; useful local reference fixture | Dynamic growth is not eviction. A local VHD accumulates written data. A VHD hosted on ordinary Rclone VFS still inherits its cache/writeback limitations | Control fixture only, not a cloud storage engine |
| ProjFS | Built-in projection callbacks for hierarchical data | Microsoft targets fast backing stores; projection alone does not supply the required bounded dirty-write store and cloud transaction protocol | Lower priority; no prototype |
| Cloud Files API | Built-in placeholders, ranged hydration, sync integration | Pinning and in-sync/exclusive-handle dehydration requirements complicate active-file eviction; hydration alone is not a guaranteed dirty-cache budget | Investigate only if mounted tests justify it; no prototype |

Sources: [Rclone VFS cache](https://rclone.org/commands/rclone_mount/#vfs-file-caching), [WinFsp API](https://winfsp.dev/doc/WinFsp-API-winfsp.h/), [WinSpd README](https://github.com/winfsp/winspd), [WinSpd interface](https://github.com/winfsp/winspd/blob/master/inc/winspd/winspd.h), [Virtual Disk API](https://learn.microsoft.com/en-us/windows/win32/api/virtdisk/), [ProjFS guidance](https://learn.microsoft.com/en-us/windows/win32/projfs/projected-file-system), [Cloud Files API](https://learn.microsoft.com/en-us/windows/win32/api/cfapi/), [placeholder conversion/dehydration constraints](https://learn.microsoft.com/en-us/windows/win32/api/cfapi/nf-cfapi-cfconverttoplaceholder), [pin states](https://learn.microsoft.com/en-us/windows/win32/api/cfapi/ne-cfapi-cf_pin_state). The current direct CfDehydratePlaceholder documentation URL returned 404; do not treat that missing page as a capability verdict.

### Relevant open-source implementations

- **[s3backer](https://github.com/archiecobbs/s3backer/blob/master/README.md):** block objects under a normal filesystem, clean-only LRU eviction, asynchronous writes, sequential readahead, optional file-backed cache. Useful block-cache prior art, not a Windows/TeraBox solution. Its README's historical S3 consistency statements are not evidence of today's TeraBox or S3 guarantees. Its assumption that missing objects mean zero must NOT be applied to referenced-but-missing V2 chunks.
- **[JuiceFS](https://github.com/juicedata/juicefs/blob/main/README.md):** separates metadata engine from object storage; documents chunks/slices/4 MiB blocks and transactional metadata. Apache-2.0 source, includes Windows guidance. Worth evaluating, but its own Windows, provider, resource and hard-quota behavior remain untested here. Metadata service/backend choices must not quietly introduce paid infrastructure.
- **[Rclone chunker](https://rclone.org/chunker/):** splits uploaded files into objects and has transaction/metadata schemes. It is an overlay for object-size limits, not evidence that Rclone VFS can evict dirty parts of an open game file. Rename-based operations add requests; unknown-size streaming can require a temporary copy. A chunker toggle does not satisfy the hard budget by itself.
- **WinFsp/WinSpd samples and tests:** reuse their API/testing patterns, not a new custom kernel driver. Validate current signed release provenance and Windows 10/11 support before installing a block-device prototype.

### Licensing gate

LocalDrive currently states **no license is granted for its application source**. WinFsp and WinSpd are GPLv3 with a conditional FLOSS exception; a public GitHub repository alone is not FLOSS licensing. WinSpd's exception conditions cover linking to its DLL and distributing unmodified installers and include a non-proprietary combination condition. Review dependency combinations (including Microsoft runtime/WebView components) rather than assuming an MIT label on LocalDrive alone resolves everything. The owner must approve an appropriate licensing/distribution path. With no paid dependencies, do not assume a commercial license is available for use. This is a release gate, not legal advice. See [WinSpd license](https://github.com/winfsp/winspd/blob/master/License.txt), [`licenses/WinFsp-License.txt`](../../licenses/WinFsp-License.txt), and [`README.md`](../../README.md).

## TeraBox findings

Pinned source: `gulp79/rclone-extra` revision `56bf13885494819bc801302ddf881279bdac7262`; not necessarily identical to the locally installed DEV binary used for the scratch mount.

| Question | Source evidence | Conclusion / remaining experiment |
|---|---|---|
| Ranged reads? | `Object.Open` calls `fs.FixRangeOption`, forwards options to HTTP GET of a download link | Request path supports ranges; actual 206, Content-Range, byte correctness, expiry and cost unverified |
| Partial updates? | `Object.Update` invokes `apiFileUpload` with complete object size and overwrite mode 3 | No arbitrary offset-write primitive exposed by this implementation; multipart upload is not in-place patching |
| Empty/unknown-size objects? | `Put`, `PutUnchecked`, `Update` reject zero or unknown size | Must represent empty files outside raw TeraBox object namespace |
| Object size? | `apiFileUpload` rejects non-premium sizes >4 GiB, premium >128 GiB | Source-enforced limits, not a claim about current service plans; 150 GB is game size, but individual asset files can also exceed 4 GiB |
| Concurrency? | `upload_threads` defaults to 5; non-premium upload chunks are 4 MiB | Client has parallel multipart code; no measured safe account-wide concurrency or bandwidth |
| Integrity? | Multipart upload compares MD5 and final create hash; `Hashes()` advertises none | Need V2-owned cryptographic checksums and validated mapping; do not depend on advertised backend hashes |
| Durability/resume? | Precreate -> upload parts -> create; upload ID and progress held in call state | No durable crash-resume ledger demonstrated; successful API response is not a documented atomic root publication guarantee |
| Credentials? | Browser cookie and JS token; official access path commented as unfinished | Preserve the current sign-in/DPAPI route; no credentials were accessed here |

Primary source: [terabox.go](https://github.com/gulp79/rclone-extra/blob/56bf13885494819bc801302ddf881279bdac7262/backend/terabox/terabox.go) (`Open` ~705, `Update` ~740, `Put` ~376); [api.go](https://github.com/gulp79/rclone-extra/blob/56bf13885494819bc801302ddf881279bdac7262/backend/terabox/api.go) (`apiFileUpload` ~502); [util.go](https://github.com/gulp79/rclone-extra/blob/56bf13885494819bc801302ddf881279bdac7262/backend/terabox/util.go) (`getChunkSize` ~121).

### Required isolated provider experiment

Use an explicitly designated disposable cloud directory, not the existing game library. Authenticate locally; never put cookies or signed URLs in reports. Upload known random nonempty objects (256 KiB, 1 MiB, 4 MiB), then:

1. Request start, interior, final and unsatisfiable byte ranges; check status, Content-Range, byte count and SHA-256. Abort/bound responses if Range is ignored (200), rather than silently buffering a full large object.
2. Test 1/2/4 concurrent requests; collect P50/P95/P99, 429/403, bytes and request counts. Use bounded retries with cancellation/backoff, not an account stress test.
3. Interrupt uploads and final-create acknowledgments; retry idempotently, relist and read back independently. Reauthenticate/refresh expired URLs without logging secrets.
4. Test metadata-generation publication, stale listings, object read-after-create, rename/replacement and deletion visibility; document guarantees not established by the API.
5. Check orphan cleanup, free quota, object-count limitations and provider terms. Referenced missing/corrupt data must be an error, never synthesized zeros.

No provider experiment has run yet. TeraBox feasibility remains a blocker.

### Other providers

- **Google Drive:** official blob download API documents Range requests; exports are different. Candidate adapter, not a promise of free capacity/performance for a 150 GB game. [Official download guide](https://developers.google.com/workspace/drive/api/guides/manage-downloads).
- **OneDrive:** official Graph documents ranges on the preauthenticated download URL and warns a range can be ignored with HTTP 200. Candidate with response-size validation; access URLs are secrets. [Official download API](https://learn.microsoft.com/en-us/graph/api/driveitem-get-content?view=graph-rest-1.0).
- **User-owned SFTP/WebDAV/local object-store fixtures:** useful no-new-service controls if the user already has storage. They are not free hosted infrastructure by assumption; capacity, Range support, write atomicity and maintenance depend on the server.
- **S3-compatible stores:** valuable development fixtures/prior art. Do not fund a production design through assumed free trials, paid buckets, egress or request quotas. No provider has been established here to guarantee free 150 GB capacity plus gaming-grade service.

## Proposed storage contract to test, not implemented

```text
Steam/game -> [native NTFS + block adapter | native WinFsp filesystem]
           -> bounded scheduler + persistent journal + chunk map
           -> immutable checked chunks + versioned metadata -> TeraBox adapter
```

- Keep V1's ordinary-file TeraBox mount separate. V2 gets an explicit, versioned cloud namespace with read-only import/migration tooling later. Chunked games will not appear as normal usable game files in TeraBox's web UI. Never silently rewrite V1 files or delete the originals.
- Single writer per volume initially; recovery must reject or fence a second writer. A process mutex alone is insufficient across machines; remote fencing/lease support is an open provider requirement. No multi-writer promise.
- Separate sector/page size from cloud-object size. Compare 64–256 KiB subblocks and 256 KiB/1/4 MiB cloud chunks. A 4 KiB patch must not imply reuploading a multi-GB asset; read-modify-write amplification within a chunk still requires measurement. Don't load a 150 GB block map entirely into RAM by default.
- Reserve storage **before accepting writes**. Count clean + dirty + journal + indexes + temporary upload/download buffers + compaction/recovery headroom + log quota, using allocated disk bytes, not merely logical sparse lengths. OS page cache/RAM and application install footprint are separately reported. A 10 GB setting is unsafe when only 10 GB is physically free; keep an explicit OS/free-space reserve and reject/reduce impossible configurations.
- Never evict dirty data until payload **and recoverable mapping/root** are confirmed persisted. An uploaded orphan chunk is not committed data. Version acknowledgments so a stale upload cannot mark a later write clean. Idempotent retries must tolerate a lost acknowledgment.
- Acknowledged writes need a crash-safe local journal, bounded checkpoints and checksummed records. Define flush/FUA barriers and volume write-cache advertisement exactly. Local durability and cloud-complete synchronization are different states; never claim cloud persistence when only the local journal is durable. A local disk loss before cloud sync must be documented distinctly from process/system-crash recovery.
- For a block device, preserve sector/flush ordering across NTFS journal and metadata writes; UNMAP must not discard dirty newer data or older recovery roots. Reserve forward-progress space for metadata and recovery. Test cold mount without relying on uncommitted local state.
- Sparse holes/zero files are explicit map metadata, not absent downloads. Allocation reservations and logical EOF are distinct. Report virtual free space honestly relative to cloud quota and local write backpressure; do not fake unlimited writable capacity.
- When disconnected and dirty space fills, stop accepting additional writes with bounded wait/error/cancellation; do not discard dirty blocks, hang indefinitely or secretly enlarge the cache. Sustainable install speed cannot exceed upload drainage indefinitely.
- SHA-256 per immutable chunk and integrity-protected roots; check size/version before serving data. Checksums alone do not authenticate a maliciously replaced manifest; authenticated metadata/encryption keys and rollback policy require a security design.

### Gaming scheduler experiments

Start with demand-read priority and bounded sequential readahead, not a complex predictor. Compare LRU with a small frequency/recency policy and scan-resistant admission. Keep per-game access traces local and bounded; a block device needs an explicit way to associate reads with games/files before promising file-aware pinning. Reserve a bounded startup set; pinned bytes cannot exceed the total budget. Throttle background uploads during gameplay but retain a minimum dirty-drain rate and never starve flush barriers. Readahead is cancellable and subordinate to demand, quota and measured bandwidth/RTT.

**Hard limits:** a working set larger than cache over a slow connection can stutter. Offline cache misses cannot succeed. Steam verification may require reading every byte over the network without retaining every byte locally. Some games may scan all assets before launch. Consequently “never retain the entire game locally” is a feasible storage goal, but “every game starts before any full scan under every network condition” is not a supportable universal guarantee. No executable modification, DRM bypass or anti-cheat interference is proposed.

## Next decision gates

1. Owner resolves licensing/distribution constraints; validate signed WinSpd deployment with Secure Boot intact. No unsigned/test-signing workaround.
2. Establish provider range, upload, root-commit and concurrency behavior using the isolated experiment above.
3. Build a small persistent chunk-store spike with a strict total disk budget and crash injection at each commit boundary. The current in-memory model does **not** satisfy this gate.
4. Mount the same store under native NTFS/block and custom WinFsp adapters. Run the independent filesystem suite, then compare latency/resources with an exact, hash-verified V1 release baseline. Drivers require explicit installation approval and an isolated test disk/VM.
5. Choose the architecture only after those results; write and approve the production design before full implementation.
6. Follow [validation and release gates](VALIDATION.md) and [security findings](SECURITY-REVIEW.md). No V2 installer or gaming release until actual gameplay and recovery are verified.
