# V2 initial security review

2026-12-10. **Source review + one scratch RC denial test, not a completed security audit.** No production security changes were made in this research phase. No credentials or user account data were accessed.

## Confirmed protections already in V1

- `DriveWindow.cs:374–384`: 24 random bytes for an RC password, HTTP Basic authorization client, `RCLONE_RC_USER`/`RCLONE_RC_PASS` passed in the child's environment, server bound to `127.0.0.1`. The premise that current V1 necessarily has an unauthenticated control API is incorrect. Preserve and regression-test this protection.
- `TeraBoxSessionStore.cs`: current-user DPAPI for saved sessions, ACL restriction using the current SID, CR/LF rejection for cookies, cleanup path for temporary configs.
- `app.manifest`: `asInvoker`; installers elevate prerequisite installation, not normal filesystem operation. Beta releases improve elevated-session handling.
- `Install-LocalDrive.ps1`: engine archive SHA-256 pin; WinFsp hash + Authenticode publisher checks; Microsoft signature validation on runtime/bootstrapper downloads.
- `RcloneRunner.cs`, `MountDiagnostics.cs` and diagnostic branch: fixed sanitized failure categories instead of persisting raw provider output.
- Beta.4/.5 security descriptors target current user + SYSTEM, not Everyone. Do not replace this with broad permissions as a Steam workaround.

The scratch mount independently rejected an unauthenticated RC call with HTTP 401. No cross-user/lateral access assessment was performed on the installed app.

## Findings / action queue

| Priority | Observation and evidence | Required next action |
|---|---|---|
| High, design | V2 dirty-block eviction/root commit ordering is a data-integrity boundary; process-local model is not durable | Journal fault injection; refuse writes at quota; require payload + recoverable mapping before eviction; explicitly define flush/FUA semantics |
| High, review | `WriteRcloneConfig` writes plaintext before applying restrictive ACL. Actual exposure depends on parent ACLs; no exploit established | Create a private directory/handle with explicit ACL **before** secret bytes are written; reject reparse-point redirection; test abrupt termination and restart cleanup |
| High, distribution | Application source has no license grant; WinFsp/WinSpd FLOSS exceptions have conditions | Owner/legal review of whole distribution and dependency combination before shipping; no assumed commercial license |
| Medium, review | `DeleteRcloneConfig` suppresses delete errors; provider source saves cached tokens/host state through configuration helpers | Verify no sensitive startup config remains/reappears after failure or refresh; never log cookie/config content; investigate using a provider that need not write back secrets |
| Medium, hardening | Engine archive marker is trusted to decide whether an installed executable needs replacement; installed binary not rehashed against a binary manifest | Distinguish install provenance from post-install tamper checks; validate executed paths and store trusted binary hashes/signature provenance; same-user attacker is not fully contained by DPAPI |
| Medium, review | In DPAPI transform, managed input is cleared, but unmanaged `inputMemory` is freed without explicit zeroing; decrypted output buffer is likewise freed | Clear sensitive unmanaged buffers before release where practical; avoid claiming that all plaintext copies are erased |
| Medium, dependency | WebView2 SDK 1.0.2903.40, pinned Rclone fork, WinFsp 2.1 in stable vs 2.2 beta, .NET 10 family | Inventory exact dependencies and advisories/SBOM; upgrade only with regressions. Age alone is not proof of a CVE. No vulnerability scan or dependency patch was completed |
| Medium, upstream source | `backend/terabox/api.go` reads `threadsErrs` length outside the mutex used by worker writes (~578/580 vs ~597+); create-hash retry counter resets before comparison (~663) | Reproduce with Go race detector and injected mismatched responses; inspect cancellation/worker lifetime and retry termination. These are source-level risk candidates, not reproduced failures |
| Medium, installer | Script copies source payload to install directory before prerequisite verification; uses signed/downloaded components but app installer itself is described as unsigned | Review payload provenance, extraction/path traversal, symlink/reparse escapes, upgrade rollback, minimum patched versions and install-directory permissions; hashes alone do not authenticate a compromised manifest |
| Medium, availability | Local RC port is selected by bind-and-release; endpoints remain HTTP on loopback | Keep auth and explicit loopback, test port races, unauthorized requests, remote binding and process ownership. Never solve failures with `--rc-no-auth` |
| Required, untested | Provider URLs/metadata/chunk maps are untrusted inputs | Reject traversal/absolute/device/ADS names where inappropriate; bound sizes/counts; verify checksums and versions; avoid forwarding cookies across arbitrary redirects; no broad recursive cleanup based on remote paths |

Source citations: [stable DriveWindow](https://github.com/RaveroCreates/LocalDrive/blob/558ef87/DriveWindow.cs), [session storage](https://github.com/RaveroCreates/LocalDrive/blob/558ef87/TeraBoxSessionStore.cs), [installer](https://github.com/RaveroCreates/LocalDrive/blob/558ef87/Install-LocalDrive.ps1), [pinned upload implementation](https://github.com/gulp79/rclone-extra/blob/56bf13885494819bc801302ddf881279bdac7262/backend/terabox/api.go), [licenses and architecture](ARCHITECTURE.md).

## Release security gates

- Authenticated loopback-only control channel; no credentials in args/logs/reports. Per-user ACLs; SYSTEM only where necessary for Steam service; test a second Windows account and denied access.
- Signed/pinned driver/dependency downloads, redirect/provenance verification and fail-closed tamper tests. Secure Boot and antivirus remain enabled. No new unsigned kernel driver or test-signing mode.
- Separate minimally privileged UI/provider from privileged disk-management actions; scope installation/uninstallation to owned resources, never blanket process termination.
- Validate path traversal, malformed metadata, huge ranges, integer overflow, corrupt checksums, stale roots, broken uploads, untrusted URLs, token expiration and unauthorized filesystem/control access.
- Define encrypted/authenticated metadata and recovery-key handling where threat model demands it; SHA-256 alone is not malicious-actor authentication.
- Scan exact release dependencies and installer; document antivirus detections with reproducible samples. Do not promise “no antivirus detections,” disable protection, or exclude directories automatically.
- Independent security review and crash-integrity evidence before public gaming claims. No such audit has yet been completed.
