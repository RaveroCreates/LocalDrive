# TeraBox provider prototype

The Go helper and `TeraBoxTransport` (.NET) prepare a private-pipe connection. Build the UI helper with `Build-V1Helper.ps1`: its login check links the pinned `gulp79/rclone-extra@56bf13885494819bc801302ddf881279bdac7262` backend, rather than reimplementing login as a single HTTP request. The build overlays a narrow bridge and uses the existing exact archive materialized under `.pi/research-cache/rclone-extra/`; it does not edit the pinned tree, install disk-backed rclone config, or reuse the V1 profile. The untagged standard-library build is an offline protocol probe. See `dependencies.lock.json` and [third-party notices](../../../THIRD_PARTY_NOTICES.md).

## Phase 5A mounted sessions

The Windows app starts one helper through `TeraBoxTransport.StartAsync`. With `v1backend`, the first verified object operation creates a `LocalDriveSession` for that helper. Subsequent uploads, verifications and authenticated reads share the same TeraBox backend, REST client and HTTPS pool. A new sign-in starts a separate helper. The pipe processes one frame at a time.

The pool uses the benchmark's two connections per host, eight idle connections overall, 90-second idle timeout and 30-second TCP keepalive. The existing helper deadlines still apply. Each operation gets its own 20-request budget, signed links, redirect checks, upload permissions and trace. Reuse of a regional upload host requires an explicit successful response, an approved host and a positive, unexpired lifetime. Each upload still checks the destination cookie. A transfer or integrity failure discards the backend, locator and directory hint. The helper keeps its cumulative byte budget and never automatically resubmits a failed PUT.

The write format remains 256 KiB maximum with independent SHA-256 readback. Reads still fetch and verify the full object before returning a slice. The standalone benchmark's cleanup and bulk-upload operations are outside this protocol.

### Offline regression tests

With the pinned sources available, run the build below from the repository root, then run

```powershell
$cache = (Resolve-Path .pi/research-cache).Path
Push-Location prototypes/phase2/Provider
try {
    go test -count=1 ./...
    go test -count=1 -mod=mod "-modfile=$cache/terabox-v1.mod" "-overlay=$cache/terabox-v1-overlay.json" -tags v1backend -v ./...
} finally { Pop-Location }
```

`TestMountedPersistentSession` uses a loopback TLS server and synthetic credentials. It checks connection and backend reuse, expiry, missing expiry, reconnects, locator refusal and corrupt data. The [transport comparison](../../../docs/research/MOUNTED-TRANSPORT-COMPARISON.md) records test results and remaining live checks.

## Build only

From the repository root:

```powershell
& .pi/research-cache/dotnet-10.0.405/dotnet.exe build prototypes/phase2/LocalDriveV2.TeraBoxProbe -c Release -o .pi/research-cache/terabox-signin-active-host
& prototypes/phase2/Provider/Build-V1Helper.ps1
```

No helper launch or live network access is needed to build. The pinned-backend helper built successfully; its build metadata names the pinned source path. The pinned build passed the synthetic sign-in suite, including an approved regional redirect with distinct cookies, fail-closed redirects without matching cookies, and failed or malformed root responses. No credentialed retry or window restart was made for this change.

## Sign-in window

From the repository root after building the helper, run this in PowerShell:

```powershell
& .pi/research-cache/dotnet-10.0.405/dotnet.exe .pi/research-cache/terabox-signin-active-host/LocalDriveV2.TeraBoxProbe.dll "$PWD\.pi\research-cache\terabox-helper-v1-flow.exe"
```

Sign in on the official page in the private WebView2 window, then choose **Check my connection**. HTTPS sign-in popups open in separate windows, as in V1, with their current host shown above the page. A successful check verifies the session and performs one bounded, read-only top-level root listing; all returned root entries are discarded. It does not mount a drive or retain metadata. Failure messages distinguish session rejection, HTTP restrictions, redirects, network errors, and unsupported responses without displaying credentials or response bodies. Keep the window open if the session is needed, and close it when done. Credentials are not passed on the command line or saved by the helper; do not paste them into chat.

An exact-read caller must supply the IDs for an existing disposable `LocalDriveV2Research/<run-id>/<volume-id>` namespace and the SHA-256/length key of a pre-created nonempty object named `<sha256>-<length>`. The direct read probe expects the object to exist. The mounted V1-backed writer creates its own disposable directories.

The helper accepts only the apex and `www` HTTPS origins of `terabox.com` and `1024terabox.com`, plus the observed sign-in host `dm.1024terabox.com`. The window prefers the active approved host and obtains cookies independently for each approved API origin and path. The active-host case passes in the pinned offline suite. The authentication flow follows a bounded redirect only when the destination is approved and has its own matching browser cookie. The read-only root check runs at the accepted login origin. The direct probe keeps exact-key metadata and downloads on the same origin, follows no redirects and sends no browser cookie to the download URL. No environment-configured HTTP proxy is used. A CDN on another origin or unsupported API/range behavior fails closed. The direct probe requires an exact HTTP 206/full-object range and a matching SHA-256 before returning any slice. Reads verify the full object, so even a small slice charges its full length (plus a bounded overflow probe) against the 512 MiB per-helper object-read allowance.

The opt-in `--binary-io` popup action sends one 64 KiB binary through the pinned V1 multipart implementation, under newly generated run and volume folders. Object creation uses no-overwrite mode. Success requires exact metadata and an independent SHA-256 readback; no delete, purge or recycle-bin operation is exposed. The mounted writable overlay uses the same pinned helper through the app transport.

**Live binary result:** 65,536 bytes were uploaded to the generated disposable path and independently read back with SHA-256 `dbfb61534b827db3a9f1e11e52b9ce5f7f5c819221dc56708b6ff52256987192`. The pinned token-page request to `dm.1024terabox.com/` returned HTTP 302 to `/login`; the upload succeeded using the session token from the authenticated files page on the same origin instead of following the login redirect. The locator returned `kul-cdata.1024terabox.com`, restricted to the exact multipart route and a separately scoped cookie. The initial `dm-d.terabox.com` link returned HTTP 403. V1's alternate signed route for the same object returned `dm-d.1024terabox.com`, which redirected once to `kul-ddata.1024terabox.com`. The helper follows only this exact regional delivery hop and uses only destination-scoped browser cookies. Diagnostics never include cookie, token, query or opaque path values.

### WinSpd checkpoint integration

Pass the helper path and `--publish-arena ARENA_DIR RUN_ID VOLUME_ID LOGICAL_BYTES CACHE_BYTES RECEIPT_PATH` to the sign-in executable. Use the existing WinSpd volume ID in 32-hex format, a fresh run ID, and an unmounted arena. Open the files page, verify the connection, then choose **Publish unmounted arena**. Only mapped chunks are uploaded; the digest-addressed root is uploaded last and its trusted receipt saved locally. For **Restore into fresh local arena**, pass `--restore-arena` with the same IDs and geometry, the receipt, and a new arena directory. It validates the root and every chunk before promoting the result. Use the existing WinSpd `open` command to mount a completed restore. These two explicit checkpoint commands operate separately from background writeback and preserve the original arena.

The first publish stopped on a 256 KiB chunk's HTTP 403 and the first restore attempt stopped on a chunk read. Resuming the original disposable namespace re-resolved each existing object without overwriting it, completed all readbacks, and published receipt `3fb8ab05a632ca3961a67f5dc331d60001cc73ae1dd9512c6e218952d3230ee6` (2,124-byte manifest, 52 mapped 256 KiB chunks, 13 MiB logical chunk data). The fresh restore downloaded and verified the manifest and chunks, mounted as native NTFS on `F:\`, and read the original 1 MiB fixture with SHA-256 `91EDB83A5CC73D795A57DAE8E87B623EB6F86F80A0209631B564624772993CC1`. Windows confirmed safe dismount; both arenas were preserved. No redirect/cookie policy was loosened. The precise cause of the original HTTP 403 was not captured; do not infer that the object size itself was the cause.
