# LocalDrive

LocalDrive is a Windows desktop app that mounts a TeraBox account as a drive letter. Browse files in File Explorer and compatible Windows apps; choose where its working cache is stored.

## Download for Windows x64

- **Stable (recommended):** [Download LocalDrive v1.4.1](https://github.com/RaveroCreates/LocalDrive/releases/download/v1.4.1/LocalDrive-1.4.1-Setup-win-x64.exe). The installer reached **243 GitHub downloads** on Dec 7, 2026 ([download counter](https://api.github.com/repos/RaveroCreates/LocalDrive/releases/assets/676735759)).
- **Testing only:** [LocalDrive v1.4.2 Beta 5](https://github.com/RaveroCreates/LocalDrive/releases/tag/v1.4.2-beta.5). Try this build if you want to test the experimental Steam changes.

> The TeraBox connector is unofficial and community-maintained. A successful browser sign-in does not guarantee that TeraBox will accept the session when connecting the drive.

## Install

1. Download the recommended Windows x64 installer above.
2. Run setup. If WinFsp is missing, setup downloads its official signed installer, verifies its SHA-256 and Authenticode signature, and asks Windows to install it with the normal administrator prompt.
3. Sign in to TeraBox in LocalDrive, select a free drive letter, then choose **Connect drive**.

The one-file installer bundles LocalDrive and its compact TeraBox-only engine. WinFsp is not included: setup downloads the official WinFsp 2.1 installer only if the driver is missing, then checks the pinned SHA-256 and publisher signature before installing it. .NET Desktop Runtime and WebView2 are also fetched from Microsoft only when missing. Internet access is needed for any missing prerequisite. Windows SmartScreen can identify the setup EXE as an unknown publisher because the project does not have a code-signing certificate.

## Use the drive and cache

- **Connect:** Sign-in runs in LocalDrive's own WebView2 profile. The app does not import cookies from Chrome or another browser. Select a free drive letter and connect; the engine checks the saved session as part of mounting.
- **Read:** Files are fetched from TeraBox as Windows applications request them. rclone's full VFS cache holds fetched data and supports random access.
- **Write:** Changes are staged in the cache and uploaded after the application closes the file. Wait for pending uploads before disconnecting or exiting.
- **Cache folder:** Choose a writable folder on any available drive other than the selected mount letter. Moving the cache to another disk moves future cache use there; it does not copy or erase data from your TeraBox account.
- **Cleanup target:** The 1–4096 GB value is a cleanup limit for old cached data, not reserved space. Open files and pending uploads may temporarily exceed it. Folder and size changes apply after reconnecting.
- **Background:** Closing the window sends LocalDrive to the notification area. The mounted engine stays running to serve Windows file requests and complete uploads. When hidden, the UI stops transfer polling. Use the tray menu to reconnect, disconnect, reopen the window, or exit. Starting LocalDrive again restores the existing window.

Directory listings are cached for up to two minutes. Recent remote changes may take that long to appear. The mount uses 0755 file and directory permission modes for Windows execute access; Windows security and individual applications can still prevent an executable from launching from a cloud-backed drive.

## Sign-in and privacy

The login session is stored under `%LOCALAPPDATA%\LocalDrive` encrypted with Windows DPAPI for the current Windows user. A temporary engine configuration is created for mount startup and removed after the mount is ready. Connection diagnostics store a failure stage and sanitized category; they do not store raw provider output, cookies, signed URLs, or remote file names. Settings and the selected cache are local to this Windows profile unless the user chooses another cache location.

This app uses a community-maintained, unofficial TeraBox backend because the official API does not provide unrestricted access to a full personal account for this use. TeraBox can change or restrict its web service, so sign-in or mounting can stop working without a LocalDrive update. Review [third-party notices](THIRD_PARTY_NOTICES.md) for versions, sources, and licenses.

## Troubleshooting

- **Sign-in completes but the drive does not connect:** sign-in captures a browser session; the provider can still reject it when the drive starts. Try signing in again. Check `%LOCALAPPDATA%\LocalDrive\connection-status.json` for the failed stage and category.
- **The engine exits during mount:** check `%LOCALAPPDATA%\LocalDrive\mount-failure.json`. It contains the exit code and a sanitized failure category. It intentionally omits raw engine output and credentials.
- **WinFsp is missing:** run setup again and approve its signed driver installation. Restart Windows if the installer requests it.
- **Drive letter unavailable:** choose another unused letter.
- **Cache folder rejected:** choose a writable directory on an attached drive, separate from the selected virtual drive.
- **Disconnect waits or fails:** close files opened from the virtual drive and wait for uploads to finish before retrying.
- **Executable will not launch:** first verify the file can be read and copied. Execution also depends on Windows' loader, the remote file response, and application requirements; LocalDrive does not disable Windows protections.

To inspect the settings UI without signing in or mounting a drive, start `LocalDrive.exe --preview-ui` from its install folder. In this preview, sign-in and connect are disabled.

## Build and verify

Requirements for a source build: Windows x64 and the .NET 10 SDK. A tagged release additionally builds the compact engine from the pinned `rclone-extra` source; Git and Go are used by the release workflow. WinFsp is downloaded and signature-checked by the installer when needed.

```powershell
dotnet publish .\LocalDrive.csproj -c Release -r win-x64 --self-contained false
```

The optional `--verify-file-ops` mode creates a random test folder and file under `T:\`, reads and copies the file, then deletes the test items. Run it only while `T:` is the intended test drive and you are comfortable creating and deleting temporary items in that account.

To make the local one-file setup package without a release engine, run:

```powershell
./Build-Standalone.ps1
```

That source package may fetch its pinned engine during installation. GitHub Actions builds the compact engine and packages the one-file installer when a `v*` tag is pushed. See [the release workflow](.github/workflows/release.yml). Generated setup files, downloaded dependencies, build output, logs, and cache data are excluded from Git.

## Project and license

- [Feature status and known limits](FEATURE_STATUS.md)
- [Release history](CHANGELOG.md)
- [Third-party notices and licenses](THIRD_PARTY_NOTICES.md)
- [Security reporting](SECURITY.md)

No license is currently granted for the LocalDrive application source. The third-party components retain the licenses described in their notices.
