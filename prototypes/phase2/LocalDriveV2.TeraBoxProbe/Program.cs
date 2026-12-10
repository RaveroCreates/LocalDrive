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
        if (args.Length is < 1 or > 2 || !Path.IsPathFullyQualified(args[0]) || !File.Exists(args[0]) ||
            (args.Length == 2 && (!Path.IsPathFullyQualified(args[1]) || !Directory.Exists(args[1]))))
        {
            MessageBox.Show("Launch this window with the absolute path to the locally built TeraBox helper.", "TeraBox sign-in");
            return;
        }
        new Application().Run(new SignInWindow(args[0], args.Length == 2 ? args[1] : null));
    }
}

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
    private readonly string? _fixtureDirectory;
    private string FixtureName => $"{_runId}-{FixtureHash}-{FixtureLength}";
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private readonly string _volumeId = Guid.NewGuid().ToString("N");
    private TeraBoxTransport? _transport;
    private bool _closed;

    internal SignInWindow(string helper, string? fixtureDirectory)
    {
        _helper = helper;
        _fixtureDirectory = fixtureDirectory;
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
        if (_fixtureDirectory is not null) layout.Children.Add(_upload);
        layout.Children.Add(_connect);
        layout.Children.Add(_browser);
        UpdateRemoteKey();
        Content = layout;

        Loaded += async (_, _) => await InitializeAsync();
        _connect.Click += async (_, _) => await ConnectAsync();
        _read.Click += async (_, _) => await ReadFixtureAsync();
        _upload.Click += async (_, _) => await UploadFixtureAsync();
        _files.Click += (_, _) =>
        {
            var web = _browser.CoreWebView2;
            var host = new Uri(web.Source).IdnHost;
            var origin = host.EndsWith("1024terabox.com", StringComparison.Ordinal) ? "https://www.1024terabox.com" : Origin;
            web.Navigate(origin + "/main");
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

    private async Task ConnectAsync()
    {
        _connect.IsEnabled = false;
        try
        {
            var web = _browser.CoreWebView2;
            if (!IsTrustedPage(web.Source))
            {
                _status.Text = "Return to the TeraBox page after signing in, then check the connection again.";
                return;
            }
            var candidate = await ReadSessionAsync(web);
            if (_closed) return;
            if (candidate is null)
            {
                _status.Text = "Finish signing in on the TeraBox page, then try again.";
                return;
            }
            _status.Text = "Checking your TeraBox session…";
            var (origin, cookies) = candidate.Value;
            var transport = await TeraBoxTransport.StartAsync(_helper, _runId, _volumeId, origin, cookies, _closing.Token, disposableFixture: true);
            if (_closed) { await transport.DisposeAsync(); return; }
            _transport = transport;
            _status.Text = "TeraBox accepted this session and verified top-level folder access. No file was read and no drive was mounted.";
            _read.IsEnabled = true;
            _files.IsEnabled = true;
            _upload.IsEnabled = true;
        }
        catch (TeraBoxSignInException e) { if (!_closed) _status.Text = e.Message; }
        catch (OperationCanceledException) { if (!_closed) _status.Text = "The local helper timed out while checking sign-in."; }
        catch (ArgumentException) { if (!_closed) _status.Text = "The browser session does not fit the helper's credential format, or the helper path is invalid."; }
        catch (Exception) { if (!_closed) _status.Text = "The local helper could not start or its pipe closed before sign-in could be verified."; }
        finally
        {
            if (!_closed) _connect.IsEnabled = _transport is null;
        }
    }

    private void UpdateRemoteKey()
    {
        _remoteKey.Text = $"Disposable test object: /LocalDriveV2Research/{FixtureName}";
    }

    private async Task UploadFixtureAsync()
    {
        _upload.IsEnabled = false;
        if (_transport is null || _fixtureDirectory is null) return;
        try
        {
            var web = _browser.CoreWebView2;
            if (!IsTrustedPage(web.Source)) throw new IOException("Not a TeraBox page");
            const string check = """
                (() => {
                  const candidate = new URL(location.href);
                  const hash = candidate.hash.includes('?') ? new URLSearchParams(candidate.hash.split('?')[1]) : null;
                  const path = candidate.searchParams.get('path') || hash?.get('path');
                  if (path !== null && path !== undefined) return path === '/LocalDriveV2Research';
                  const crumbs = [...document.querySelectorAll('.wp-s-pan-file-main__nav-item-title')]
                    .map(el => el.textContent.trim()).filter(Boolean);
                  return (crumbs.length === 1 && crumbs[0] === 'LocalDriveV2Research') ||
                    (crumbs.length === 2 && crumbs[0] === 'All Files' && crumbs[1] === 'LocalDriveV2Research');
                })()
                """;
            if (await web.ExecuteScriptAsync(check) != "true")
            {
                _status.Text = "No upload: the web address did not prove the exact disposable folder.";
                return;
            }
            const string locateUploadInput = """
                (() => {
                  const buttons = [...document.querySelectorAll('button.nd-file-list-toolbar-action-item')]
                    .filter(el => el.textContent.trim() === 'Upload');
                  if (buttons.length !== 1) return false;
                  for (let host = buttons[0].parentElement, i = 0; host && i < 4; host = host.parentElement, i++) {
                    const inputs = host.querySelectorAll('input[type=file]:not([webkitdirectory]):not([directory]):not([disabled])');
                    if (inputs.length === 0) continue;
                    if (inputs.length !== 1) return false;
                    inputs[0].setAttribute('data-localdrive-fixture-input', 'true');
                    return true;
                  }
                  return false;
                })()
                """;
            if (await web.ExecuteScriptAsync(locateUploadInput) != "true")
            {
                _status.Text = "No upload: the page did not expose a unique file field attached to its Upload button.";
                return;
            }
            using var doc = JsonDocument.Parse(await web.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{}"));
            var rootId = doc.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32();
            var selector = JsonSerializer.Serialize(new { nodeId = rootId, selector = "input[type=file][data-localdrive-fixture-input=true]" });
            using var inputs = JsonDocument.Parse(await web.CallDevToolsProtocolMethodAsync("DOM.querySelectorAll", selector));
            var nodes = inputs.RootElement.GetProperty("nodeIds");
            if (nodes.GetArrayLength() != 1)
            {
                _status.Text = "No upload: the official page did not expose one unambiguous file-upload field.";
                return;
            }
            // Recheck destination after asynchronous browser calls before selecting a file.
            if (!IsTrustedPage(web.Source) || await web.ExecuteScriptAsync(check) != "true") return;
            var file = Path.Combine(_fixtureDirectory, FixtureName);
            using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write("abc"u8);
            await web.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", JsonSerializer.Serialize(new { nodeId = nodes[0].GetInt32(), files = new[] { file } }));
            _status.Text = "Submitted the three-byte fixture to the official upload field. Upload completion is not yet verified.";
        }
        catch (Exception) { if (!_closed) _status.Text = "The local upload operation did not verify successful submission."; }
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

    private static async Task<(string Origin, Dictionary<string, Dictionary<string, string>> Cookies)?> ReadSessionAsync(CoreWebView2 web)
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
            foreach (string path in new[] { "/api/check/login", "/api/list", "/", "/api/filemetas" })
            {
                var cookies = await web.CookieManager.GetCookiesAsync(origin + path);
                var valid = cookies.Where(c => (c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow) &&
                    !string.IsNullOrWhiteSpace(c.Value)).DistinctBy(c => c.Name).ToArray();
                if (valid.Any(c => c.Name == "ndus")) routes[path] = string.Join("; ", valid.Select(c => c.Name + "=" + c.Value));
            }
            if (routes.Count > 0) headers.Add(origin, routes);
            if (routes.ContainsKey("/api/check/login")) selected ??= origin;
        }
        return selected is null ? null : (selected, headers);
    }

    private static bool IsTrustedPage(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.IdnHost is "terabox.com" or "1024terabox.com" ||
         uri.IdnHost.EndsWith(".terabox.com", StringComparison.Ordinal) ||
         uri.IdnHost.EndsWith(".1024terabox.com", StringComparison.Ordinal));
}
