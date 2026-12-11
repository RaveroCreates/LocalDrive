# WinSpd lifecycle implementation plan

> **For agentic workers:** Use the executing-plans workflow. Keep storage-pressure testing paused.

**Goal:** Reliably start, identify, stop and restart an owned writable WinSpd NTFS checkpoint without using `Get-Disk` as a readiness gate.

**Architecture:** Separate Windows PnP presence from disk readiness. Verify WinSpd's full storage ID, disk geometry, writable attributes and GPT data partition using native device queries, then associate the volume by its extent. Revalidate the same identity under the volume lock before flushing and dismounting. Reuse the verified TeraBox pipe and arena enrollment; no filesystem/storage algorithm changes.

**Acceptance:** Three bounded start–stop–restart cycles with the existing NTFS fixture readable, confirmed disappearance after each stop, and no user-payload writes.

- [x] Reproduce the old readiness failure while independently querying PnP and the exact WinSpd interface.
- [x] Verify native identity and accessibility against the current owned instance; reject a wrong full device GUID and wrong GPT partition GUID.
- [x] Implement guarded stop and restart, distinguishing absent interface, delayed volume, identity mismatch, offline disk and read-only mode. Never format or act on unrelated disks.
- [x] Run three consecutive live cycles (zero payload bytes), including final stop and independent inventory. Transcript: `.pi/research-cache/phase5-safe-stop/cycle-retry2.jsonl`; exit 0. Each restart passed writable NTFS access and each stop confirmed disappearance.
