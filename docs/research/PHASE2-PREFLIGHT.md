# Phase 2 planning preflight — 2026-12-10

Read-only checks performed while preparing the Phase 2 plan. **No Phase 2 implementation, driver installation, account access or Steam test has run.** Phase 1 results remain separate.

## Repository and host

- Branch: `v2/architecture-research`; starting commit `a0a67cb`; initially clean. No change to `main`, tags or releases.
- WinFsp installed/running; WinSpd installation directory absent and no WinSpd driver found by the driver query.
- `dotnet --list-sdks`: no installed SDKs. `go version`: Go 1.27.4, windows/amd64.
- Current process is not elevated.
- `Confirm-SecureBootUEFI`: **unknown**, error `Unable to set proper privileges. Access was denied.` This is not evidence Secure Boot is disabled or supported by WinSpd.
- D: reported 44,824,440,832 bytes free. The ~10 GB free-space target has not been imposed.

## WinSpd download/signature inspection

Official GitHub latest-release API returned `v1.0B1`, published 2020-12-22, asset `winspd-1.0.20357.msi` (2,195,456 bytes).

- Source: https://github.com/winfsp/winspd/releases/tag/v1.0B1
- Download: https://github.com/winfsp/winspd/releases/download/v1.0B1/winspd-1.0.20357.msi
- Downloaded only for inspection into ignored research cache; **not executed or installed**.
- Locally computed SHA-256: `f1157eef805dcbec78a477f2b4ee5abc0049c8a9329444e5d18cab01d3604265`.
- `Get-AuthenticodeSignature`: `Valid`, `Authenticode`, signer `NAVIMATICS LLC`, timestamp signer `DigiCert Timestamp Responder`.
- Release API did not supply an independent asset digest. The computed digest identifies these inspected bytes; it is not an independent publisher checksum.
- Signed MSI does **not** prove its extracted kernel driver/catalog passes current Windows Code Integrity, Secure Boot, Memory Integrity or vulnerable-driver policies. Those require separate checks and an approved installation/load test.
- Source tree for tag: `55c53bc454afbbba38bd1692f52beb77ed59142f`; managed API files include `StorageUnitBase.cs`, `StorageUnitHost.cs`, `Interop.cs`; sample `tst/rawdisk-dotnet/Program.cs`.

WinFsp API returned `v2.2`, source tree `ada6de157df4fa99f5a866b6ac7af66918d6d838`; its managed API and `memfs-dotnet` sample are the reference for Prototype B. Do not assume these old/new managed wrappers compile against .NET 10 until actually built.

## Exact-tag Rclone authentication findings

Ran `git rev-parse <tag>^{commit}` and `git grep` for `rcPassword`, `DefaultRequestHeaders.Authorization`, `--rc-addr`, `RCLONE_RC_USER`, `RCLONE_RC_PASS` and `rc-no-auth` against `DriveWindow.cs` at each tag.

| Tag | Commit | Password/auth lines | Bind/credentials lines |
|---|---|---|---|
| v1.4.1 | `558ef87a5d7e8397aff58503e7e5ad1bb4d9b79d` | 375, 378 | 383–384 |
| v1.4.2-beta.1 | `bf46d6baa9254a8ccf2d0cfee09003adaab31306` | 389, 392 | 397–398 |
| v1.4.2-beta.2 | `9286b705985f82c1b1dc3d23e0eeb93fc7d27414` | 389, 392 | 397–398 |
| v1.4.2-beta.3 | `8f8622ab3f169d7dbbdfa536ed336cd49523a93e` | 486, 489 | 494–495 |
| v1.4.2-beta.4 | `6348521d876e639f4f82c8456e45ee4bf803340b` | 491, 494 | 499, 506 |
| v1.4.2-beta.5 | `590cf52450f7be64def6f642f22f1b385a18fb0d` | 495, 498 | 503, 510 |

**Source-confirmed for all six tags:** 24 cryptographically random password bytes, Basic Authorization on the client, server credentials in child environment and explicit `127.0.0.1` binding. The search found no `rc-no-auth` in these tagged `DriveWindow.cs` files. This is not a claim to have exhaustively audited every possible control endpoint or environment override.

**Not tested:** exact published stable/beta binaries' runtime behavior, wrong-password/unauthenticated endpoint matrix, cross-user process access, IPv6 binding and release-to-source provenance. Phase 1's 401 response was from an isolated DEV-engine probe, not either exact released app binary. Phase 2 must keep this distinction.

## GPL direction and ownership

`git log --all --format=%an` lists three distinct public author identities: `Raghav Sharma`, `RaghavSharma006`, `Ravero`. They may represent the same or different people. Git metadata is **not proof of copyright ownership, assignment, employer consent or authority to relicense**. The repository has no application LICENSE grant. No license has been applied.

Before applying GPL, obtain owner confirmation covering all application contributions and incorporated snippets/assets, inventory third-party files, and resolve `GPL-3.0-only` versus `GPL-3.0-or-later`. Plan default proposal is `GPL-3.0-only`, not yet approved.

Both inspected WinFsp and WinSpd license texts are GPLv3 with a FLOSS exception. The exception explicitly requires these notices **in the user interface and user-facing documentation**, plus repository links:

- `WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos` — https://github.com/winfsp/winfsp
- `WinSpd - Windows Storage Proxy Driver, Copyright (C) Bill Zissimopoulos` — https://github.com/winfsp/winspd

Preserve complete upstream copyright/license texts. Do not relicense upstream code under a different identifier or omit notices when using GPL rather than relying on the exception. Determine the applicable distribution route and corresponding-source obligations, including any modified wrapper/sample code.

Sources: tracked `licenses/WinFsp-License.txt`; https://github.com/winfsp/winspd/blob/v1.0B1/License.txt (the release-tag text was also inspected and has the same listed exception conditions); root `LocalDrive.csproj`, `README.md`, `THIRD_PARTY_NOTICES.md` and Git history. Inventory each copied file's own header and transitive dependency license before reuse.

Dependency matrix to finish before licensing: .NET runtime/libraries (MIT components with notices), upstream wrappers (GPLv3/exception), pinned rclone-extra and all transitive Go modules (not merely top-level MIT), WebView2 SDK vs proprietary Evergreen runtime, build/test tools and copied samples. Phase 2 console prototypes should avoid linking/bundling WebView2 entirely; that does not resolve licensing of the complete V1 application distribution. No paid-license path is authorized.

## Execution resources

Model registry confirms `openai-codex/gpt-5.6-luna` for lower-tier implementation and `openai-codex/gpt-6-astra` for strong review. This records requested routing, not a cost estimate or a claim that the current parent model has changed. The Phase 1 researcher tool-allowlist failure remains unresolved; do not launch that role expecting web tools.
