# Phase 2 local storage probes

This is an executable, disposable **local append-only journal probe**, not a reusable arena or storage engine. It uses bounded logical journal/config bytes, durable local flushes, ordered single-writer admission, and no reclamation. `StoreMetrics.LogicalStorageBytes` is logical file-length accounting only; it is not a physical allocation bound. Chunk size is configuration evidence only: placement, writer enrollment, bounded-memory indexing, cache-copy ownership, remote behavior, adapters, and crash/power-loss guarantees remain deferred.

The probe truncates only a verified incomplete terminal frame. A complete malformed/checksum-invalid frame fails closed and is preserved. Existing complete frames are never discarded merely because they exceed an older reader limit.

`BoundedArena` is the independent Phase 2 physical-bound seam. It computes a fixed NTFS arena from the byte budget (including two WAL epochs, two checkpoint banks, two superblocks, two maximum-chunk workspaces and bounded progress space), derives slots from the remaining budget, preallocates a non-sparse/non-compressed `arena.bin`, and verifies Windows allocation evidence on reopen. Direct sidecars in the owned directory are rejected. Writes are offset-bounded and cannot increase EOF. The test configures a 150 GiB logical capacity, but it does not mount or exercise a 150 GiB disk. An interrupted creation may leave the arena file for inspection; use a fresh disposable directory, not a directory containing user data.

The Windows allocation check verifies the completed arena file, not a bound on transient allocation during creation, other runtime files, or shared NTFS overhead.

## Arena-backed stream

`ArenaChunkStore` is the integration probe: one sparse stream, whole-chunk writes, one reserved copy-on-write slot, and SHA-256 verification. It flushes payload, WAL body, and commit marker in that order. At checkpoint it flushes the inactive bank and empty WAL epoch before publishing both superblocks. The old epoch is reusable only after that handover. A same-path NTFS file share denies a second writable open; it is not global writer enrollment.

The process-kill fixture stops an owned child at two boundaries: after a WAL body flush but before its commit marker, and after the first of two superblock flushes. Reopen verifies acknowledged data (including the last chunk of the 150 GiB logical stream), rejects over-capacity new chunks, and verifies unchanged physical allocation on overwrite and recovery. The 256 KiB case also fills and automatically rotates a WAL epoch. Integrated fixtures have three data slots; the 1 GiB test below measures the separate arena geometry, not a 1 GiB integrated workload.

### Read-only provider smoke check

`LocalDriveV2.TeraBoxProbe` adds one manual **Read this test object** action after the initialized session check. The dedicated smoke mode allows exactly one read of the generated `/LocalDriveV2Research/<run-id>-<SHA-256>-3` key and rejects other requests before contacting TeraBox. If the official UI contains exactly the three bytes `abc` at that key, the helper attempts one metadata lookup and one full-object `Range: bytes=0-2` download, then compares all bytes and SHA-256. Normal run/volume object routing is unchanged. Optional operator launch with a second local fixture directory argument exposes a one-shot upload control. It requires the live page to prove the exact disposable destination and expose a unique official file-upload field. The live upload guard stopped before file submission; live file-read compatibility is still unverified.

Offline checks and artifacts:

```text
cd D:/v2/prototypes/phase2/Provider && go test .                 # exit 0, 10 passed
D:/v2/.pi/research-cache/dotnet-10.0.405/dotnet.exe build D:/v2/prototypes/phase2/LocalDriveV2.TeraBoxProbe -c Release --no-restore  # exit 0
D:/v2/.pi/research-cache/dotnet-10.0.405/dotnet.exe run --project D:/v2/prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite all --arena-1g  # exit 0, 154 assertions
```

After adding the single-fixture smoke mode, the default Go suite passed 11 checks and the pinned `v1backend` suite passed 18 (including exact path and no-second-request assertions). The paired artifacts are `.pi/research-cache/terabox-helper-fixture-one.exe` and `.pi/research-cache/terabox-signin-fixture-proof/LocalDriveV2.TeraBoxProbe.dll`. The disposable fixture directory is `.pi/research-cache/terabox-fixture/`. No live file read or completed upload was observed.

This probe does not yet cover partial-range or multi-chunk transactions, namespace metadata, dirty remote eviction, global writer enrollment, mounted drivers, or system/power-loss recovery. It is not a production storage engine.

Run all configured options with the verified SDK:

```text
D:/v2/.pi/research-cache/dotnet-10.0.405/dotnet.exe run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite all
D:/v2/.pi/research-cache/dotnet-10.0.405/dotnet.exe run --project prototypes/phase2/LocalDriveV2.Tests -c Release -- --suite arena --arena-1g
```

Observed on this Windows host with the 1 GiB arena budget, after reopening:

| Chunk | NTFS allocation (bytes) |
| --- | ---: |
| 256 KiB | 1,073,491,968 |
| 1 MiB | 1,072,705,536 |
| 4 MiB | 1,070,608,384 |
| 16 MiB | 1,062,219,776 |

The Release build and full suite with `--suite all --arena-1g` passed 154 assertions across all four chunk sizes, including eight controlled process kills. At saturation and after recovery/reuse, the three-slot integrated fixtures held exactly 39,596,032 / 41,955,328 / 51,392,512 / 89,141,248 bytes respectively. These are local NTFS measurements, not mounted-filesystem or power-loss results.
