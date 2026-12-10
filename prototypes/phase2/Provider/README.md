# Read-only TeraBox provider prototype

The Go helper and `TeraBoxTransport` (.NET) prepare a private-pipe connection. Build the UI helper with `Build-V1Helper.ps1`: its login check links the pinned `gulp79/rclone-extra@56bf13885494819bc801302ddf881279bdac7262` backend, rather than reimplementing login as a single HTTP request. The build overlays a narrow bridge and uses the existing exact archive materialized under `.pi/research-cache/rclone-extra/`; it does not edit the pinned tree, install disk-backed rclone config, or reuse the V1 profile. The untagged standard-library build is an offline protocol probe. See `dependencies.lock.json` and [third-party notices](../../../THIRD_PARTY_NOTICES.md).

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

A future exact-read caller must supply the IDs for an existing disposable `LocalDriveV2Research/<run-id>/<volume-id>` namespace and the SHA-256/length key of a pre-created nonempty object named `<sha256>-<length>`. This prototype does not create the namespace or upload the object.

The helper accepts only the apex and `www` HTTPS origins of `terabox.com` and `1024terabox.com`, plus the observed sign-in host `dm.1024terabox.com`. The window prefers the active approved host and obtains cookies independently for each approved API origin and path. The active-host case passes in the pinned offline suite. The authentication flow follows a bounded redirect only when the destination is approved and has its own matching browser cookie. The read-only root check runs at the accepted login origin. Exact-key metadata and download requests remain same-origin and do not follow redirects; no cookie goes to the download URL. No environment-configured HTTP proxy is used. A CDN on another origin or unsupported API/range behavior fails closed. The helper requires an exact HTTP 206/full-object range and a matching SHA-256 before returning any slice. Reads verify the full object, so even a small slice charges its full length (plus a bounded overflow probe) against the 512 MiB per-helper object-read allowance.

The opt-in `--binary-io` popup action sends one 64 KiB binary through the pinned V1 multipart implementation, under newly generated run and volume folders. Object creation uses no-overwrite mode. Success requires exact metadata and an independent SHA-256 readback; no delete, purge or recycle-bin operation is exposed. Filesystem sync is not wired to this path.

**Live binary result:** 65,536 bytes were uploaded to the generated disposable path and independently read back with SHA-256 `dbfb61534b827db3a9f1e11e52b9ce5f7f5c819221dc56708b6ff52256987192`. The pinned token-page request to `dm.1024terabox.com/` returned HTTP 302 to `/login`; the upload succeeded using the session token from the authenticated files page on the same origin instead of following the login redirect. The locator returned `kul-cdata.1024terabox.com`, restricted to the exact multipart route and a separately scoped cookie. The initial `dm-d.terabox.com` link returned HTTP 403. V1's alternate signed route for the same object returned `dm-d.1024terabox.com`, which redirected once to `kul-ddata.1024terabox.com`. The helper follows only this exact regional delivery hop and uses only destination-scoped browser cookies. Diagnostics never include cookie, token, query or opaque path values.

### WinSpd checkpoint integration

Pass the helper path and `--publish-arena ARENA_DIR RUN_ID VOLUME_ID LOGICAL_BYTES CACHE_BYTES RECEIPT_PATH` to the sign-in executable. Use the existing WinSpd volume ID in 32-hex format, a fresh run ID, and an unmounted arena. Open the files page, verify the connection, then choose **Publish unmounted arena**. Only mapped chunks are uploaded; the digest-addressed root is uploaded last and its trusted receipt saved locally. For **Restore into fresh local arena**, pass `--restore-arena` with the same IDs and geometry, the receipt, and a new arena directory. It validates the root and every chunk before promoting the result. Use the existing WinSpd `open` command to mount a completed restore. This is explicit checkpoint/restore, not background writeback or a live remote cache, and it does not clear the original arena.

The first publish stopped on a 256 KiB chunk's HTTP 403 and the first restore attempt stopped on a chunk read. Resuming the original disposable namespace re-resolved each existing object without overwriting it, completed all readbacks, and published receipt `3fb8ab05a632ca3961a67f5dc331d60001cc73ae1dd9512c6e218952d3230ee6` (2,124-byte manifest, 52 mapped 256 KiB chunks, 13 MiB logical chunk data). The fresh restore downloaded and verified the manifest and chunks, mounted as native NTFS on `F:\`, and read the original 1 MiB fixture with SHA-256 `91EDB83A5CC73D795A57DAE8E87B623EB6F86F80A0209631B564624772993CC1`. Windows confirmed safe dismount; both arenas were preserved. No redirect/cookie policy was loosened. The precise cause of the original HTTP 403 was not captured; do not infer that the object size itself was the cause.
