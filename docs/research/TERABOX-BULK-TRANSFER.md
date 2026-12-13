# TeraBox bulk transfer: what the transport actually supports

Sources: [OpenAPI §§3.4.1–4, 3.4.8](https://www.terabox.com/integrations/docs) (cached English extract), [vendor CLI reference](https://github.com/terabox-storage/skills/blob/7cfbad3d56dbb34b4c2aa9709e4e048e968d5984/terabox-storage/reference/terabox-commands.md), pinned `backend/terabox/api.go:502–795` and `terabox.go:705–765` at `56bf13885494819bc801302ddf881279bdac7262`, and `prototypes/phase2/TeraBoxBench/backend_bridge.go.txt` (`BenchSession.Upload`). OpenAPI and the authenticated browser transport are distinct; evidence from one is not a guarantee about the other.

| Operation | Evidence |
|---|---|
| Folder upload in one request/session | CLI documents recursive upload; backend uses one path and upload ID per file. No shared upload session found. |
| Folder download in one stream | CLI documents recursive download; OpenAPI returns individual file links. No aggregate byte stream or server-generated folder archive found in the inspected interfaces. |
| Batch initialize | One precreate path per file; verified per-file counts below. No multi-file init contract found. |
| Batch publish | Create takes one destination and that upload’s ordered shard list. No multi-file or atomic commit contract found. Batch file management is copy/move/rename/delete, not upload publication. |
| Replace 4 MiB inside 32 MiB | `Update` passes the full source to upload with whole-file overwrite. No committed-range patch or guaranteed unchanged-shard reuse found. |
| Append | Shard sequence numbers are scoped to an unfinished upload. No append-to-committed-file operation found. |
| Assemble independent cloud files | Documented and verified assembly of one upload’s parts is not concatenation of existing file IDs. No cross-object compose found. |
| Split into independent objects | No server-side range-copy or split into new file IDs found. A range read does not create an object. |

Counted prior authenticated disposable traces under `.pi/research-cache/terabox-stress/`: `5a0e4ecb63c24cf3b661b8cb88f5f955`, eight 128 MiB files: 8 precreate + 256 part + 8 create = 272 upload requests, excluding verification/control traffic. Seven payload SHA-256 checks finished in that run; the eighth passed in the resume stage of `9a9ba7d2c7a24264a372274416c2e109`. No fresh HTTP requests or new rejection: no supported primitive for the eight requested wire-level operations was identified. Do not infer a provider-wide ban or cross-file assembly from CLI deduplication.

Recommendation: group small logical files/regions in modest immutable packs, record object ID/offset/length/digest in a versioned manifest, and publish the manifest last after checking new packs. Change only affected packs; use separate objects for large independently replaced files. This gives logical publication, not a provider-side transaction.
