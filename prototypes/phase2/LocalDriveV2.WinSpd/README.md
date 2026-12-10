# LocalDrive V2 WinSpd volume

The x64 host uses the existing WinSpd managed SDK and `ArenaChunkStore`. Windows owns the filesystem and ACLs. Writes return only after the engine flushes the slot and the WAL commit marker. WinSpd caching and UNMAP are disabled. A single 4 KiB sector per callback keeps each write within one atomic chunk commit; this is slow and must not be used to predict Steam performance. There is no cloud synchronization or clean-slot eviction in this host yet.

## Reproduce locally

Use the signed WinSpd 2021 Beta 1.0.20357 release and an elevated Windows PowerShell console. The test tools assume the project-local .NET SDK and cached WinSpd artifacts described in the Phase 2 notes. Build `LocalDriveV2.WinSpd.csproj` in Release, then run `Invoke-LocalNtfsCheck.ps1` to create a fresh disposable 1 GiB disk and 128 MiB arena. It leaves the disk running. The script checks the generated product and volume IDs, path, capacity, host process, and partition identity; it refuses non-disposable or already-formatted targets. `Test-LocalNtfsRecovery.ps1` checks ACLs, allocation, random writes, and a local dismount/reopen. Use `-KeepMounted` to run only the file checks, then `-RemountOnly` from an elevated shell to reuse those results without rewriting fixtures.

## Actual Windows results

- Installed WinSpd 1.0.20357 (MSI, x64 `.sys`, and x64 `.cat` Authenticode valid; Windows reported the driver running). The stock 512 MiB rawdisk appeared in Windows when elevated; its non-elevated run failed with Win32 error 5.
- The V2 host exposed two disposable 1 GiB devices. The second passed native `Format-Volume -FileSystem NTFS` and a 1 MiB byte check on `F:\`. The first was independently observed as NTFS, passed the same byte check on `E:\`, and passed the ACL, allocation, random-write and remount checks. The Windows partition lookup for the first run required switching from `Get-Partition -DiskId` to a read-only lookup on the revalidated disk; destructive commands use the device path or verified partition object.
- NTFS denied reads with an explicit `ReadData` deny ACL and allowed them when the original ACL was restored. Windows reported 8,388,608 allocated bytes for the non-sparse test file. Sixteen flushed 4 KiB random writes took 17,867.15 ms total and the file matched its expected SHA-256.
- The first volume was locked, flushed, dismounted and reopened in a new host. Both file SHA-256 values matched. Arena allocation was exactly 133,967,872 bytes both before and after, within its 134,217,728-byte limit. Two arenas occupy 267,935,744 bytes total. This excludes shared NTFS metadata and the OS page cache.
- The explicitly formatted volume's one 1 MiB write-through plus flush took 3,350.90 ms (~0.30 MiB/s). Readback plus hashing took 94.02 ms (~10.6 MiB/s); read caching was not controlled. These are local fixture timings, not steady-state or cloud benchmarks.
- No live TeraBox file read/write, cloud remount, clean-cache clearing, or Steam install was run. No changes to personal TeraBox files. The existing TeraBox helper has verified sign-in/root access but does not implement writable cloud storage or a durable root/restore protocol.

Vendor attribution: [WinSpd – Windows Storage Proxy Driver](https://github.com/winfsp/winspd), Copyright (C) Bill Zissimopoulos. No driver binary is included in this repository.
