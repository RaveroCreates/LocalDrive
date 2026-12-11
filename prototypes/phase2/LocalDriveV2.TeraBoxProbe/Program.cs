using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LocalDriveV2.Core;
using LocalDriveV2.Core.Provider;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LocalDriveV2.TeraBoxProbe;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is [var executable, var mode, var arena, var run, var volume, var logical, var cache, var receipt] &&
            mode is "--publish-arena" or "--restore-arena" or "--serve-cloud" or "--serve-cloud-write" && Path.IsPathFullyQualified(executable) && File.Exists(executable) &&
            Path.IsPathFullyQualified(arena) && Guid.TryParseExact(run, "N", out _) && Guid.TryParseExact(volume, "N", out _) &&
            long.TryParse(logical, out long logicalBytes) && long.TryParse(cache, out long cacheBytes) && Path.IsPathFullyQualified(receipt))
        {
            var options = new BoundedArenaOptions(arena, cacheBytes, logicalBytes, 256 * 1024);
            var operation = new ArenaOperation(options, receipt, mode == "--restore-arena", mode is "--serve-cloud" or "--serve-cloud-write", mode == "--serve-cloud-write");
            new Application().Run(new SignInWindow(executable, true, [run, volume], operation));
            return;
        }
        if (args.Length is not (1 or 2 or 4) || !Path.IsPathFullyQualified(args[0]) || !File.Exists(args[0]) ||
            (args.Length > 1 && args[1] != "--binary-io") ||
            (args.Length == 4 && (!Guid.TryParseExact(args[2], "N", out _) || !Guid.TryParseExact(args[3], "N", out _))))
        {
            MessageBox.Show("Launch this window with the absolute path to the locally built TeraBox helper.", "TeraBox sign-in");
            return;
        }
        new Application().Run(new SignInWindow(args[0], args.Length > 1, args.Length == 4 ? args[2..] : null));
    }
}

internal sealed record ArenaOperation(BoundedArenaOptions Options, string ReceiptPath, bool Restore, bool Serve, bool Writable);

internal sealed class SignInWindow : Window
{
    private const string Origin = "https://www.terabox.com";
    private readonly WebView2 _browser = new();
    private readonly TextBlock _status = new() { Margin = new Thickness(16, 4, 16, 12), TextWrapping = TextWrapping.Wrap, Text = "Opening the official TeraBox sign-in page…" };
    private readonly TextBlock _address = new() { Margin = new Thickness(16, 12, 16, 4), Text = "Opening www.terabox.com…" };
    private readonly Button _connect = new() { Content = "Check my connection", Margin = new Thickness(16), Padding = new Thickness(16, 8, 16, 8), IsEnabled = false };
    private readonly Button _read = new() { Content = "Read this test object", Margin = new Thickness(16, 8, 16, 8), Padding = new Thickness(16, 8, 16, 8), IsEnabled = false };
    private readonly Button _files = new() { Content = "Open TeraBox files", Margin = new Thickness(16, 4, 16, 4), IsEnabled = false };
    private readonly Button _upload = new() { Content = "Upload one disposable fixture", Margin = new Thickness(16, 4, 16, 4), IsEnabled = false };
    private const string FixtureHash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private const int FixtureLength = 3;
    private readonly TextBlock _remoteKey = new() { Margin = new Thickness(16, 2, 16, 2), TextWrapping = TextWrapping.Wrap };
    private readonly CancellationTokenSource _closing = new();
    private readonly string _helper;
    private readonly bool _binaryIo;
    private readonly bool _verifyOnly;
    private readonly ArenaOperation? _arena;
    private string FixtureName => $"{_runId}-{FixtureHash}-{FixtureLength}";
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private readonly string _volumeId = Guid.NewGuid().ToString("N");
    private TeraBoxTransport? _transport;
    private bool _closed;

    internal SignInWindow(string helper, bool binaryIo, string[]? existing, ArenaOperation? arena = null)
    {
        _helper = helper;
        _binaryIo = binaryIo;
        _verifyOnly = existing is not null;
        _arena = arena;
        if (existing is not null)
        {
            _runId = existing[0];
            _volumeId = existing[1];
            _upload.Content = arena switch { { Writable: true } => "Serve writable cloud disk", { Serve: true } => "Serve read-only cloud disk", { Restore: true } => "Restore into fresh local arena", { Restore: false } => "Publish unmounted arena", _ => "Verify existing binary fixture" };
            if (arena is { Writable: true }) _files.Content = "Reconnect helper from signed-in files page";
        }
        Title = "TeraBox connection — LocalDrive V2";
        Width = 960;
        Height = 720;
        MinWidth = 600;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        System.Windows.Automation.AutomationProperties.SetAutomationId(_address, "SignInOrigin");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_status, "SignInStatus");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_remoteKey, "FixtureRemoteKey");
        var layout = new DockPanel();
        DockPanel.SetDock(_address, Dock.Top);
        DockPanel.SetDock(_status, Dock.Top);
        DockPanel.SetDock(_remoteKey, Dock.Top);
        DockPanel.SetDock(_connect, Dock.Bottom);
        DockPanel.SetDock(_read, Dock.Bottom);
        DockPanel.SetDock(_files, Dock.Bottom);
        DockPanel.SetDock(_upload, Dock.Bottom);
        layout.Children.Add(_address);
        layout.Children.Add(_status);

        layout.Children.Add(_remoteKey);
        layout.Children.Add(_read);
        layout.Children.Add(_files);
        if (_binaryIo) layout.Children.Add(_upload);
        layout.Children.Add(_connect);
        layout.Children.Add(_browser);
        UpdateRemoteKey();
        Content = layout;

        Loaded += async (_, _) => await InitializeAsync();
        _connect.Click += async (_, _) => await ConnectAsync();
        _read.Click += async (_, _) => await ReadFixtureAsync();
        _upload.Click += async (_, _) => await UploadFixtureAsync();
        _files.Click += async (_, _) =>
        {
            if (_arena is { Writable: true })
            {
                await ReconnectFromFilesPageAsync();
                return;
            }
            NavigateToFilesPage();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _closing.Cancel();
            if (_transport is not null) _transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _browser.Dispose();
        };
    }

    private async Task InitializeAsync()
    {
        try
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalDriveV2Research", "SignInWebView");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (_closed) return;
            await InitializeBrowserAsync(_browser, environment, _address);
            if (_closed) return;
            var web = _browser.CoreWebView2;
            web.NavigationCompleted += (_, e) =>
            {
                if (_transport is not null) return;
                if (e.IsSuccess) _status.Text = "Sign in on TeraBox, then click Check my connection. This will not mount or write to your drive.";
                else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    _status.Text = "TeraBox could not load. Check your connection and reopen this window.";
                _connect.IsEnabled = e.IsSuccess;
                if (_binaryIo) _files.IsEnabled = e.IsSuccess;
            };
            web.Navigate(Origin + "/login");
        }
        catch (Exception)
        {
            if (!_closed) _status.Text = "The sign-in browser could not start. Check that Microsoft Edge WebView2 Runtime is installed.";
        }
    }

    // The separate, shared-profile sign-in popup follows the V1 WebView2 flow.
    private async Task InitializeBrowserAsync(WebView2 view, CoreWebView2Environment environment, TextBlock address)
    {
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        options.ProfileName = "TeraBoxProbe";
        await view.EnsureCoreWebView2Async(environment, options);
        if (_closed) return;
        var web = view.CoreWebView2;
        web.Settings.IsPasswordAutosaveEnabled = false;
        web.Settings.IsGeneralAutofillEnabled = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.IsWebMessageEnabled = false;
        web.NavigationStarting += (_, e) =>
        {
            if (e.Uri == "about:blank") return;
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            {
                e.Cancel = true;
                _status.Text = "An insecure sign-in navigation was blocked.";
            }
            else address.Text = "Sign-in site: " + uri.IdnHost;
        };
        web.NewWindowRequested += async (_, e) =>
        {
            using var deferral = e.GetDeferral();
            e.Handled = true;
            var popupBrowser = new WebView2();
            var popupAddress = new TextBlock { Margin = new Thickness(12), Text = "Opening sign-in provider…" };
            var layout = new DockPanel();
            DockPanel.SetDock(popupAddress, Dock.Top);
            layout.Children.Add(popupAddress);
            layout.Children.Add(popupBrowser);
            var popup = new Window
            {
                Title = "TeraBox sign-in", Width = 860, Height = 720, Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = layout,
            };
            popup.Closed += (_, _) => popupBrowser.Dispose();
            try
            {
                await InitializeBrowserAsync(popupBrowser, environment, popupAddress);
                if (_closed) { popupBrowser.Dispose(); return; }
                e.NewWindow = popupBrowser.CoreWebView2;
                popup.Show();
            }
            catch (Exception)
            {
                popupBrowser.Dispose();
                if (!_closed) _status.Text = "The sign-in popup could not open. Retry from the TeraBox page.";
            }
        };
    }

    private void NavigateToFilesPage()
    {
        var web = _browser.CoreWebView2;
        var host = new Uri(web.Source).IdnHost;
        var origin = host.EndsWith("1024terabox.com", StringComparison.Ordinal) ? "https://www.1024terabox.com" : Origin;
        web.Navigate(origin + "/main");
    }

    private async Task ReconnectFromFilesPageAsync()
    {
        var web = _browser.CoreWebView2;
        if (_transport is not null)
        {
            await _transport.DisposeAsync();
            _transport = null;
        }
        _connect.IsEnabled = false;
        _upload.IsEnabled = false;
        _read.IsEnabled = false;
        _files.IsEnabled = false;
        try
        {
            var origin = new Uri(web.Source).IdnHost.EndsWith("1024terabox.com", StringComparison.Ordinal)
                ? "https://www.1024terabox.com" : Origin;
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<CoreWebView2NavigationCompletedEventArgs>? handler = null;
            handler = (_, e) =>
            {
                web.NavigationCompleted -= handler;
                completed.TrySetResult(e.IsSuccess);
            };
            web.NavigationCompleted += handler;
            web.Navigate(origin + "/main");
            if (!await completed.Task.WaitAsync(TimeSpan.FromSeconds(30), _closing.Token))
            {
                _status.Text = "TeraBox files page did not load; the existing browser session remains open.";
                return;
            }
            var page = new Uri(web.Source);
            if (!TeraBoxTransport.IsSupportedOrigin(page.GetLeftPart(UriPartial.Authority)) || page.AbsolutePath is not ("/main" or "/disk"))
            {
                _status.Text = "TeraBox did not keep the signed-in files page open; no new helper connection was made.";
                return;
            }
            _connect.IsEnabled = true;
            await ConnectAsync();
        }
        catch (OperationCanceledException) { if (!_closed) _status.Text = "Helper reconnect canceled; the browser session remains open."; }
        catch (TimeoutException) { if (!_closed) _status.Text = "TeraBox files page timed out; the browser session remains open."; }
        catch (Exception) { if (!_closed) _status.Text = "Helper reconnect failed safely; the browser session remains open."; }
        finally
        {
            if (!_closed) { _connect.IsEnabled = _transport is null; _files.IsEnabled = _binaryIo || _transport is not null; }
        }
    }

    private async Task ConnectAsync()
    {
        _connect.IsEnabled = false;
        _files.IsEnabled = false;
        try
        {
            var web = _browser.CoreWebView2;
            if (!IsTrustedPage(web.Source))
            {
                _status.Text = "Return to the TeraBox page after signing in, then check the connection again.";
                return;
            }
            var candidate = await ReadSessionAsync(web, _binaryIo);
            if (_closed) return;
            if (candidate is null)
            {
                _status.Text = "Finish signing in on the TeraBox page, then try again.";
                return;
            }
            _status.Text = "Checking your TeraBox session…";
            var (origin, cookies) = candidate.Value;
            string? uploadToken = null;
            if (_binaryIo && Uri.TryCreate(web.Source, UriKind.Absolute, out var page) &&
                page.GetLeftPart(UriPartial.Authority) == origin && page.AbsolutePath is "/main" or "/disk")
            {
                // Tokens stay in the local WebView-to-helper path, never in UI or logs.
                var value = await web.ExecuteScriptAsync("typeof window.jsToken === 'string' && window.jsToken.length <= 2048 ? window.jsToken : null");
                if (string.Equals(web.Source, page.AbsoluteUri, StringComparison.Ordinal)) uploadToken = JsonSerializer.Deserialize<string>(value);
            }
            if (_arena is { Writable: true } && uploadToken is null)
            {
                _status.Text = "The signed-in files page did not provide its download token. Reconnect from the files page before serving the cloud disk.";
                return;
            }
            var transport = await TeraBoxTransport.StartAsync(_helper, _runId, _volumeId, origin, cookies, _closing.Token,
                disposableFixture: !_binaryIo, uploadToken: uploadToken);
            if (_closed) { await transport.DisposeAsync(); return; }
            _transport = transport;
            _status.Text = uploadToken is not null
                ? "TeraBox accepted this session and verified top-level folder access. Signed-download token is held in memory only."
                : "TeraBox accepted this session and verified top-level folder access. No file was read and no drive was mounted.";
            _read.IsEnabled = !_binaryIo;
            _files.IsEnabled = true;
            _upload.IsEnabled = true;
        }
        catch (TeraBoxSignInException e) { if (!_closed) _status.Text = e.Message; }
        catch (OperationCanceledException) { if (!_closed) _status.Text = "The local helper timed out while checking sign-in."; }
        catch (ArgumentException) { if (!_closed) _status.Text = "The browser session does not fit the helper's credential format, or the helper path is invalid."; }
        catch (Exception) { if (!_closed) _status.Text = "The local helper could not start or its pipe closed before sign-in could be verified."; }
        finally
        {
            if (!_closed) { _connect.IsEnabled = _transport is null; _files.IsEnabled = _binaryIo || _transport is not null; }
        }
    }

    private void UpdateRemoteKey()
    {
        _remoteKey.Text = _arena is null ? $"Disposable test object: /LocalDriveV2Research/{FixtureName}"
            : $"Cloud checkpoint: /LocalDriveV2Research/{_runId}/{_volumeId}/";
    }

    private async Task UploadFixtureAsync()
    {
        _upload.IsEnabled = false;
        _read.IsEnabled = false;
        bool serving = _arena is { Serve: true };
        if (serving) _files.IsEnabled = false;
        if (_transport is null) return;
        try
        {
            if (_arena is not null)
            {
                await RunArenaOperationAsync(_arena);
                return;
            }
            var payload = new byte[64 * 1024];
            new Random(417).NextBytes(payload);
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
            var key = new ContentObjectKey(digest, payload.Length);
            _remoteKey.Text = $"Disposable binary object: /LocalDriveV2Research/{_runId}/{_volumeId}/{digest}-{payload.Length}";
            _status.Text = _verifyOnly ? "Verifying the existing 64 KiB V1 object without writing…" : "Uploading and verifying one 64 KiB binary object through the V1 backend…";
            if (_verifyOnly) await _transport.VerifyUploadedAsync(key, payload, _closing.Token);
            else await _transport.PutAsync(key, payload, _closing.Token);
            _status.Text = $"Independent V1 readback verified: {payload.Length} bytes, SHA-256 {digest}.";
        }
        catch (TeraBoxWriteException e) { if (!_closed) _status.Text = e.Message; }
        catch (TeraBoxReadException e) { if (!_closed) _status.Text = e.Message; }
        catch (StoreIntegrityException) { if (!_closed) _status.Text = "The cloud checkpoint or a chunk failed integrity verification."; }
        catch (IOException) { if (!_closed) _status.Text = "Arena or receipt I/O failed. No successful restore was reported."; }
        catch (OperationCanceledException) { if (!_closed) _status.Text = "Binary transfer timed out or canceled; no verification receipt."; }
        catch (Exception) { if (!_closed) _status.Text = "The bounded V1 transfer did not produce a verification receipt."; }
        finally
        {
            if (!_closed && serving)
            {
                _files.IsEnabled = true;
                _upload.IsEnabled = _transport is not null;
            }
        }
    }

    private async Task RunArenaOperationAsync(ArenaOperation operation)
    {
        var transport = _transport!;
        var volume = Guid.ParseExact(_volumeId, "N");
        var ct = _closing.Token;
        if (operation.Restore || operation.Serve)
        {
            _status.Text = operation.Serve ? "Loading cloud disk mapping only…" : "Restoring verified cloud chunks into a fresh arena…";
            ContentObjectKey receipt;
            if (operation.Writable && (File.Exists(operation.Options.DirectoryPath + ".cloud-base") || File.Exists(operation.Options.DirectoryPath + ".cloud-base.pending")))
                receipt = CloudBlockReader.ReadBoundReceipt(operation.Options, volume);
            else
            {
                await using var input = File.OpenRead(operation.ReceiptPath);
                if (input.Length is < 1 or > 4096) throw new StoreIntegrityException("Invalid trusted receipt size");
                receipt = await JsonSerializer.DeserializeAsync<ContentObjectKey>(input, cancellationToken: ct)
                    ?? throw new StoreIntegrityException("No trusted receipt");
            }
            if (operation.Serve)
            {
                string pipeName = Guid.NewGuid().ToString("N");
                await CloudBlockPipe.ServeAsync(pipeName, operation.Options, volume, receipt, transport, (count, bytes) =>
                {
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (!_closed) _status.Text = $"Cloud pipe {pipeName}; data chunks {count}; data bytes {bytes}";
                    });
                }, ct, operation.Writable);
                if (!_closed) _status.Text += "; disconnected";
                return;
            }
            await ArenaCloudCheckpoint.RestoreAsync(operation.Options, volume, receipt, transport, ct);
            _status.Text = "Cloud checkpoint restored into a fresh arena. No drive was mounted automatically.";
            return;
        }
        if (File.Exists(operation.ReceiptPath)) throw new IOException("The receipt file already exists");
        _status.Text = "Uploading occupied chunks of the unmounted arena…";
        var result = await ArenaCloudCheckpoint.PublishAsync(operation.Options, volume, transport, ct);
        await using var output = new FileStream(operation.ReceiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, result, cancellationToken: ct);
        output.Flush(flushToDisk: true);
        _status.Text = "Cloud checkpoint published. Its SHA-256 receipt was saved locally; the arena was not cleared.";
    }

    private async Task ReadFixtureAsync()
    {
        _read.IsEnabled = false;
        try
        {
            if (_transport is null) return;
            var key = new ContentObjectKey(FixtureHash, FixtureLength);
            var bytes = await _transport.ReadRangeAsync(key, 0, FixtureLength, _closing.Token);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.Span)).ToLowerInvariant();
            _status.Text = bytes.Span.SequenceEqual("abc"u8) && digest == key.Sha256
                ? "Read succeeded: 3 bytes and SHA-256 match."
                : "Read completed but byte or digest comparison failed.";
        }
        catch (TeraBoxReadException e) { if (!_closed) _status.Text = e.Message; }
        catch (OperationCanceledException) { if (!_closed) _status.Text = "Read canceled."; }
        catch (Exception) { if (!_closed) _status.Text = "Read refused or failed safely; no file bytes were accepted."; }
    }

    private static async Task<(string Origin, Dictionary<string, Dictionary<string, string>> Cookies)?> ReadSessionAsync(CoreWebView2 web, bool binaryIo)
    {
        var current = new Uri(web.Source);
        string[] regional = ["https://www.1024terabox.com", "https://1024terabox.com"];
        string[] global = [Origin, "https://terabox.com"];
        string[] origins = current.IdnHost.EndsWith("1024terabox.com", StringComparison.Ordinal)
            ? [current.GetLeftPart(UriPartial.Authority), .. regional, .. global]
            : [current.GetLeftPart(UriPartial.Authority), .. global, .. regional];
        string? selected = null;
        var headers = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (string origin in origins.Distinct(StringComparer.Ordinal).Where(TeraBoxTransport.IsSupportedOrigin))
        {
            var routes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string path in binaryIo
                ? new[] { "/api/check/login", "/api/list", "/", "/main", "/api/filemetas", "/api/create", "/api/precreate", "/rest/2.0/pcs/file", "/rest/2.0/pcs/superfile2", "/api/home/info", "/api/download" }
                : new[] { "/api/check/login", "/api/list", "/", "/api/filemetas" })
            {
                if (path == "/main" && origin != "https://dm.1024terabox.com") continue;
                var cookies = await web.CookieManager.GetCookiesAsync(origin + path);
                var valid = cookies.Where(c => (c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow) &&
                    !string.IsNullOrWhiteSpace(c.Value)).DistinctBy(c => c.Name).ToArray();
                if (valid.Any(c => c.Name == "ndus")) routes[path] = string.Join("; ", valid.Select(c => c.Name + "=" + c.Value));
            }
            if (routes.Count > 0) headers.Add(origin, routes);
            if (routes.ContainsKey("/api/check/login")) selected ??= origin;
        }
        if (binaryIo && selected is not null)
        {
            string origin = TeraBoxTransport.UploadOrigin;
            string route = TeraBoxTransport.UploadRoute;
            var cookies = await web.CookieManager.GetCookiesAsync(origin + route);
            var valid = cookies.Where(c => (c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow) &&
                !string.IsNullOrWhiteSpace(c.Value)).DistinctBy(c => c.Name).ToArray();
            if (valid.Any(c => c.Name == "ndus"))
                headers.Add(origin, new(StringComparer.Ordinal) { [route] = string.Join("; ", valid.Select(c => c.Name + "=" + c.Value)) });
            foreach (var downloadOrigin in new[] { TeraBoxTransport.DownloadOrigin, TeraBoxTransport.RegionalDownloadOrigin, TeraBoxTransport.RegionalDeliveryOrigin })
            {
                var routes = new Dictionary<string, string>(StringComparer.Ordinal);
                var download = (await web.CookieManager.GetCookiesAsync(downloadOrigin + "/"))
                    .Where(c => c.Path == "/" && (c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow) &&
                        !string.IsNullOrWhiteSpace(c.Value)).DistinctBy(c => c.Name).ToArray();
                if (download.Length > 0)
                    routes["/"] = string.Join("; ", download.Select(c => c.Name + "=" + c.Value));
                if (selected == "https://dm.1024terabox.com" && downloadOrigin == TeraBoxTransport.RegionalDownloadOrigin)
                {
                    string locator = TeraBoxTransport.UploadLocatorRoute;
                    var scoped = (await web.CookieManager.GetCookiesAsync(downloadOrigin + locator + "?method=locateupload"))
                        .Where(c => (c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow) && !string.IsNullOrWhiteSpace(c.Value))
                        .DistinctBy(c => c.Name).ToArray();
                    if (scoped.Any(c => c.Name == "ndus"))
                        routes[locator] = string.Join("; ", scoped.Select(c => c.Name + "=" + c.Value));
                }
                if (routes.Count != 0) headers.Add(downloadOrigin, routes);
            }
        }
        return selected is null ? null : (selected, headers);
    }

    private static bool IsTrustedPage(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.IdnHost is "terabox.com" or "1024terabox.com" ||
         uri.IdnHost.EndsWith(".terabox.com", StringComparison.Ordinal) ||
         uri.IdnHost.EndsWith(".1024terabox.com", StringComparison.Ordinal));
}
