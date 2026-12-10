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

Upload, mkdir, delete, browse, purge, and recycle-bin operations are disabled. The transport is not wired into `ChunkStore` or the arena-backed probe. Signed roots, remote sync, writer authority and remote eviction remain out of scope. This is not proof that TeraBox accepts the current login/read flow.
