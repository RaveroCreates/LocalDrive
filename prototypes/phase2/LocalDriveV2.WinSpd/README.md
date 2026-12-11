# LocalDrive V2 WinSpd volume

The x64 host uses the existing WinSpd managed SDK and `ArenaChunkStore`. Windows owns the filesystem and ACLs. Writes return only after the engine flushes the slot and the WAL commit marker. WinSpd caching and UNMAP are disabled. A single 4 KiB sector per callback keeps each write within one atomic chunk commit; this is slow and must not be used to predict Steam performance. The host supports on-demand reads from a trusted TeraBox checkpoint in `cloud-read` mode. The disposable writable modes also support background publication; their write-pressure acceptance tests are separate from lifecycle verification.

## Reproduce locally

Use the signed WinSpd 2021 Beta 1.0.20357 release and an elevated Windows PowerShell console. The test tools assume the project-local .NET SDK and cached WinSpd artifacts described in the Phase 2 notes. Build `LocalDriveV2.WinSpd.csproj` in Release, then run `Invoke-LocalNtfsCheck.ps1` to create a fresh disposable 1 GiB disk and 128 MiB arena. It leaves the disk running. The script checks the generated product and volume IDs, path, capacity, host process, and partition identity; it refuses non-disposable or already-formatted targets. `Test-LocalNtfsRecovery.ps1` checks ACLs, allocation, random writes, and a local dismount/reopen. Use `-KeepMounted` to run only the file checks, then `-RemountOnly` from an elevated shell to reuse those results without rewriting fixtures.

## Actual Windows results

- Installed WinSpd 1.0.20357 (MSI, x64 `.sys`, and x64 `.cat` Authenticode valid; Windows reported the driver running). The stock 512 MiB rawdisk appeared in Windows when elevated; its non-elevated run failed with Win32 error 5.
- The V2 host exposed two disposable 1 GiB devices. The second passed native `Format-Volume -FileSystem NTFS` and a 1 MiB byte check on `F:\`. The first was independently observed as NTFS, passed the same byte check on `E:\`, and passed the ACL, allocation, random-write and remount checks. The Windows partition lookup for the first run required switching from `Get-Partition -DiskId` to a read-only lookup on the revalidated disk; destructive commands use the device path or verified partition object.
- NTFS denied reads with an explicit `ReadData` deny ACL and allowed them when the original ACL was restored. Windows reported 8,388,608 allocated bytes for the non-sparse test file. Sixteen flushed 4 KiB random writes took 17,867.15 ms total and the file matched its expected SHA-256.
- The first volume was locked, flushed, dismounted and reopened in a new host. Both file SHA-256 values matched. Arena allocation was exactly 133,967,872 bytes both before and after, within its 134,217,728-byte limit. This is preallocated physical space, not live data. `inspect` measured 21,757,952 bytes in mapped chunks for the first arena and 13,631,488 for the second. Both were subsequently locked, flushed and safely dismounted with `Stop-LocalNtfsCheck.ps1`; the arena files remain intact. These measurements exclude shared NTFS metadata and the OS page cache.
- The explicitly formatted volume's one 1 MiB write-through plus flush took 3,350.90 ms (~0.30 MiB/s). Readback plus hashing took 94.02 ms (~10.6 MiB/s); read caching was not controlled. These are local fixture timings, not steady-state or cloud benchmarks.
- `LocalDriveV2.Tests --profile-local-writes` produced a local-engine sample of 300 single-sector writes: 2,760.43 ms elapsed, including 957.50 ms in payload write/flush, 934.24 ms in WAL write/flush, 40.41 ms in checkpoints, 20.42 ms in explicit flush, and 0.78 ms in measured byte copies. Timings are not exhaustive; the remainder includes read-modify-write, hashing and control work. This did not separately measure the driver callback or cloud sync. The sector update avoids copying its engine-owned chunk a second time; the durability barriers and on-disk format are unchanged. The arena recovery suite passed 66 assertions after that change.
- No live TeraBox file read/write, cloud remount, clean-cache clearing, or Steam install was run. No changes to personal TeraBox files. The existing TeraBox helper has verified sign-in/root access but does not implement writable cloud storage or a durable root/restore protocol.

## Read-only on-demand cloud mount

Use the existing sign-in executable with `--serve-cloud NEW_CACHE_DIR RUN_ID VOLUME_ID LOGICAL_BYTES BUDGET_BYTES RECEIPT_PATH`. Open the authenticated files page, check the connection, then select **Serve read-only cloud disk**. That process downloads and verifies only the manifest initially. Run the WinSpd host elevated:

```text
LocalDriveV2.WinSpd cloud-read NEW_CACHE_DIR VOLUME_GUID LOGICAL_BYTES BUDGET_BYTES PIPE_GUID ROOT_SHA256 ROOT_LENGTH SIGNIN_PID
```

The current-user-only pipe serves only digest keys from that manifest. The elevated host verifies the pipe owner's process ID. On a miss it verifies the full chunk before caching it and serving a sector. The fixed arena replaces a cache slot on collision; it never needs to hold the whole disk. Failed mapped reads propagate as I/O errors, not zeroes; genuine holes return zeroes. A refused download link can be re-resolved once, without retrying integrity failures. Use a fresh cache directory on each mount; the prior cache is not loaded.

**Live check:** existing checkpoint, 2,124-byte manifest and 52 mapped chunks. Zero data chunks at startup. Windows mounted the disk read-only as native NTFS on `F:\`: 10 data chunks fetched through mount and volume setup, then 4 more during the 1 MiB fixture read. Total 14 chunks (3.50 MiB), excluding the manifest. File SHA-256 was `91EDB83A5CC73D795A57DAE8E87B623EB6F86F80A0209631B564624772993CC1`, matching the source. Cache arena reservation was 127.76 MiB, not 127.76 MiB downloaded. Safe dismount passed and both previous arenas were preserved. No full restore was run, and no live expiry was forced during this check.

## Disposable writable lifecycle verification

Run the current TeraBox probe with `--serve-cloud-write` and authenticate through the embedded browser. Start the writable pipe for the disposable checkpoint. The lifecycle controller consumes a JSON record with `pid`, `pipe`, `cache`, `volume` (GUID without hyphens), `logical`, `budget` (40 MiB), and `receipt` (absolute path to the trusted checkpoint receipt). Run from the same Windows session, elevated with standard UAC:

```powershell
python WinSpdLifecycle.py cycle $VolumeGuid 1073741824 --partition $ExpectedGptPartitionGuid --session $PipeSessionJson --dotnet $DotnetExe --host $WinSpdDll
```

`inventory` reports boot uptime, driver state, process candidates and matching PnP interfaces. `probe` diagnoses the enrolled device without modifying it by default. `run` accepts `status`, `restart`, or `stop` on stdin. `cycle` checks three stop/restart transitions and does a final stop without writing a test payload. The first pipe must already be ready; subsequent starts ask the same authenticated provider window to reopen the pipe against the bound checkpoint. Transport rearming uses the probe's UI Automation controls (`comtypes`) and does not inspect browser credentials.

The lifecycle controller waits for PnP and verifies the full device storage ID, geometry, exact enrolled GPT partition, volume extent, writable mode and native NTFS before assigning a free letter or touching the volume. It does not format or clear read-only/offline flags. Stop requires a volume flush, an exclusive lock, a second flush and dismount before requesting host exit. If Windows refuses the lock after bounded retries, the controller leaves the disk mounted. The legacy detach path requires exact arguments on a held process handle; its explicit disposable discard option is separate and never counts as a clean stop. On failures, consult the JSON stage output and per-host stderr. For lock diagnostics, pass `--handle-tool` the absolute path to a Microsoft-signed Sysinternals `handle64.exe` you have verified. The tool lists candidates by the owned volume’s NT name and drive letter, without closing any handles or recording file paths.

Vendor attribution: [WinSpd – Windows Storage Proxy Driver](https://github.com/winfsp/winspd), Copyright (C) Bill Zissimopoulos. No driver binary is included in this repository.
