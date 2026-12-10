# V2 research checkpoint

This is an approved research/spike phase, not approval of a production architecture.

- [x] Retrieve repository, inventory refs, isolate V2 research branch.
- [x] Initialize private project memory; check host tools.
- [x] Inspect each remote branch, Steam fixes and available diagnostic evidence.
- [x] Compare Windows architectures and open-source prior art against primary sources.
- [x] Inspect TeraBox backend source capabilities and alternatives (live behavior remains unknown).
- [x] Initial V1 security-sensitive source/dependency provenance review (not a full audit).
- [x] Run native NTFS and temporary Rclone/WinFsp local-backend probes plus an in-memory bounded-payload cache model.
- [x] Record raw measurements, environment, commands, exclusions and failures.
- [x] Present candidate approaches, conditional recommendation and blocking evidence gaps.
- [ ] Resolve licensing and validate provider behavior with a disposable authenticated directory.
- [ ] Prototype persistent bounded recovery and actual custom WinFsp/native-NTFS block adapters; compare them.
- [ ] Obtain architecture/design approval before full implementation.
- [ ] Run full compatibility/performance/security/Steam/gameplay gates; deliver installer only after acceptance.

Safety: no provider account access, production mounts, driver installs, stable-source edits, destructive disk operations, game downloads or releases in this phase. Native filesystem results and cache models are not Steam/gameplay evidence.
