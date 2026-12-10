# Throwaway V2 research probes

These scripts answer narrow feasibility questions. **None is a V2 storage engine or evidence of Steam gameplay.** They are isolated from the .NET app and do not add runtime dependencies to it.

| Script | Question | Boundary |
|---|---|---|
| `fs_probe.py` | Which allocation, mmap, lock and staging operations work on the chosen scratch filesystem? | Windows; native NTFS large-sparse test is opt-in; only temporary files |
| `rclone_probe.py` | Do those operations work through the installed WinFsp/Rclone local backend, and is its cleanup target hard? | Creates its own temporary mount; no cloud configuration/account; uses existing installed engine/driver |
| `cache_model.py` | Can clean-only eviction and generation-aware publication preserve data under bounded payload slots? | In-memory model, no disk budget or recovery claim |

Run commands, safety notes, failures and results: [BENCHMARKS.md](../docs/research/BENCHMARKS.md).
Architecture recommendation: [ARCHITECTURE.md](../docs/research/ARCHITECTURE.md).

Do not promote these scripts to production. Real engine work needs an approved design and persistent, fault-injected tests. In particular the model omits journals, real concurrency, physical disk accounting, actual cloud behavior and mapped-file adapters.
