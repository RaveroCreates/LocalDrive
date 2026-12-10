# Phase 2 plan builder-check disposition

2026-12-10. Read-only builder check performed by `openai-codex/gpt-5.6-luna`; it made no repository changes. The plan author evaluated all seven findings against the design and incorporated the decisions below. **No second independent review or implementation validation has run.**

| Finding | Disposition in revised spec/plan |
|---|---|
| Ambiguous physical-cache bound | Propose `A <= B` for all engine-owned allocated runtime bytes, plus a separately reported reserve outside B: `max(64 MiB, ceil(B/100))`, and 2 GiB free OS headroom. Volume deltas are diagnostic, not interchangeable with the invariant. Owner approval required; this does not bound unrelated/shared OS filesystem allocation. |
| WAL reclamation/wrap unsafe to guess | Define two WAL epochs/segments, quiesced checkpoint cutoff, new checkpoint/epoch flush, sequential durable publication of both superblocks, and only then retirement/reuse of old recovery state. Pin every reachable dirty/snapshot/upload reference. Fail closed if no valid recoverable generation remains. |
| No authoritative remote-root discovery | Define persisted exact signed-root intent, immutable content-addressed publication, idempotent retry of the same bytes and durable local/authority sync receipts. Cache-empty cloud reads require an explicit trusted receipt and remain read-only; lost anchors do not allow guessed latest writable recovery. |
| Flush/sync admission race | Define one admission gate with capacity-before-sequence assignment, ordered durable visibility, barrier/snapshot cutoffs, no pretense that post-admission cancellation rolls back a committed write, and stale receipt rejection. |
| Writer lock/enrollment ambiguous | Specify private DPAPI enrollment, canonical cache path/file identity, explicit-DACL global namespace+volume-ID mutex, OS abandonment/replay handling and no writable cache copies/import/takeover. |
| Formatting confirmation/race ambiguous | Bind an expiring typed confirmation to the full run/device/process identity tuple. Hold the exact device instance, revalidate before destructive steps, bind the new volume GUID to it. Number-only commands/re-enumeration alone are insufficient; block automation if tooling cannot meet this. |
| License gate unclear | Define a licensing ledger with separate owner authority/provenance/dependency/GPL-identifier approvals. Permit only approved private use of authorized sources before clearance, retaining upstream terms. No root relicensing or redistribution until cleared. |

Revised documents:
- [Design](../superpowers/specs/2026-12-10-phase2-storage-prototypes.md)
- [Implementation plan](../superpowers/plans/2026-12-10-phase2-storage-prototypes.md)

Owner decisions still required: approve the plan/cache-bound interpretation; confirm rights before applying any GPL license; approve the selected GPL identifier. Driver UAC/load/format target and account/Steam interactive actions are separately gated at execution time, not blanket permission to act on an arbitrary disk/account.

No Phase 2 code has been written and no runtime results are inferred from this review.
