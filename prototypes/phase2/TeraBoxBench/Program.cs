using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TeraBoxBench;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 2 || !Path.IsPathFullyQualified(args[0]) || !File.Exists(args[0]) || !Path.IsPathFullyQualified(args[1]))
        {
            MessageBox.Show("Run with absolute paths to the benchmark helper and output directory.", "TeraBox benchmark");
            return;
        }
        new Application().Run(new BenchmarkWindow(args[0], args[1]));
    }
}

internal sealed record PriorObject(string RunId, string Name, long Size, string Sha256);
internal sealed record SavedBenchObject(string Name, long Size, string Sha256, string Seed);
internal sealed record ReadTestSpec(string Name, string Mode, long RangeBytes, int Reads, int Concurrency);
internal sealed record ResumePlan(string RunId, string NextStage, SavedBenchObject[] CompletedObjects, SavedBenchObject[] PendingObjects, ReadTestSpec[]? ReadTests = null);
internal sealed record AuthSession(string Origin, Dictionary<string, Dictionary<string, string>> Cookies, string Token, string RunId, string[] CleanupRunIds, PriorObject? ResumeObject = null, bool SkipVerified1MiB = false, ResumePlan? ResumePlan = null);

internal sealed class BenchmarkWindow : Window
{
    private static readonly string[] AllowedOrigins = ["https://dm.1024terabox.com", "https://www.1024terabox.com", "https://www.terabox.com"];
    private static readonly string[] CookieOrigins = [.. AllowedOrigins, "https://kul-cdata.1024terabox.com", "https://dm-d.1024terabox.com", "https://kul-ddata.1024terabox.com"];
    private static readonly string[] ApiRoutes = ["/api/check/login", "/api/list", "/", "/main", "/disk", "/disk/home", "/disk/home/", "/api/filemetas", "/api/create", "/api/precreate", "/api/download", "/api/home/info", "/rest/2.0/membership/proxy/user", "/api/filemanager"];
    private readonly string _helper, _outDir, _profile;
    private readonly WebView2 _browser = new();
    private readonly TextBlock _origin = new() { Margin = new Thickness(14, 10, 14, 2), Text = "Opening TeraBox sign-in…" };
    private readonly TextBlock _status = new() { Margin = new Thickness(14, 2, 14, 10), TextWrapping = TextWrapping.Wrap, Text = "Sign in using the provider page, then open its files page." };
    private readonly Button _files = new() { Content = "Open TeraBox files", Margin = new Thickness(14, 4, 14, 4), IsEnabled = false };
    private readonly Button _verify = new() { Content = "Verify session only (no transfers)", Margin = new Thickness(14, 4, 14, 4), IsEnabled = false };
    private readonly Button _start = new() { Content = "Start benchmark", Margin = new Thickness(14, 4, 14, 10), IsEnabled = false };
    private CancellationTokenSource _closing = new();
    private Process? _worker;
    private bool _closed;

    internal BenchmarkWindow(string helper, string outputDirectory)
    {
        _helper = helper;
        _outDir = Path.GetFullPath(outputDirectory);
        _profile = Path.Combine(_outDir, "webview-private");
        Directory.CreateDirectory(_outDir);
        Title = "TeraBox streaming benchmark — disposable namespace only";
        Width = 1050; Height = 760; MinWidth = 680; MinHeight = 520;
        AutomationProperties.SetAutomationId(_origin, "BenchOrigin");
        AutomationProperties.SetAutomationId(_status, "BenchStatus");
        AutomationProperties.SetAutomationId(_files, "OpenFiles");
        AutomationProperties.SetAutomationId(_verify, "VerifySession");
        AutomationProperties.SetAutomationId(_start, "StartBenchmark");
        var layout = new DockPanel();
        DockPanel.SetDock(_origin, Dock.Top); DockPanel.SetDock(_status, Dock.Top);
        DockPanel.SetDock(_files, Dock.Bottom); DockPanel.SetDock(_verify, Dock.Bottom); DockPanel.SetDock(_start, Dock.Bottom);
        layout.Children.Add(_origin); layout.Children.Add(_status); layout.Children.Add(_files); layout.Children.Add(_verify); layout.Children.Add(_start); layout.Children.Add(_browser);
        Content = layout;
        Loaded += async (_, _) => await InitializeAsync();
        _files.Click += (_, _) => NavigateToFiles();
        _verify.Click += async (_, _) => await AuthenticateAndRunAsync(checkOnly: true);
        _start.Click += async (_, _) => await AuthenticateAndRunAsync();
        Closed += (_, _) => CloseWindow();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: _profile);
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            options.ProfileName = "TeraBoxBenchmark";
            await _browser.EnsureCoreWebView2Async(env, options);
            if (_closed) return;
            var web = _browser.CoreWebView2;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.IsWebMessageEnabled = false;
            web.NavigationStarting += (_, e) =>
            {
                if (e.Uri == "about:blank") return;
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
                { e.Cancel = true; _status.Text = "Insecure navigation blocked."; return; }
                _origin.Text = "Sign-in site: " + uri.IdnHost;
            };
            web.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) { _files.IsEnabled = true; _verify.IsEnabled = true; _start.IsEnabled = true; _status.Text = "Sign in on the provider page, then open its files page."; }
                else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) _status.Text = "TeraBox page unavailable; check the connection.";
            };
            web.Navigate("https://www.1024terabox.com/login");
        }
        catch { _status.Text = "The private WebView2 sign-in session could not start."; }
    }

    private void NavigateToFiles()
    {
        if (_browser.CoreWebView2 is not { } web) return;
        var host = new Uri(web.Source).IdnHost;
        var origin = host.EndsWith("1024terabox.com", StringComparison.OrdinalIgnoreCase) ? "https://www.1024terabox.com" : "https://www.terabox.com";
        web.Navigate(origin + "/main");
    }

    private async Task AuthenticateAndRunAsync(bool checkOnly = false)
    {
        if (_worker is not null || _closed || _browser.CoreWebView2 is not { } web) return;
        _start.IsEnabled = false; _verify.IsEnabled = false; _files.IsEnabled = false;
        try
        {
            if (!Uri.TryCreate(web.Source, UriKind.Absolute, out var page) || !AllowedOrigins.Contains(page.GetLeftPart(UriPartial.Authority), StringComparer.Ordinal) || page.AbsolutePath is not ("/main" or "/disk"))
            { _status.Text = "Open the signed-in provider files page before continuing."; return; }
            var cookies = await ReadCookiesAsync(web);
            string origin = page.GetLeftPart(UriPartial.Authority);
            if (!cookies.TryGetValue(origin, out var routes) || !routes.ContainsKey("/api/check/login"))
            { _status.Text = "The provider did not expose the scoped login cookie; no benchmark started."; return; }
            var script = "typeof window.jsToken === 'string' && /^[\\x21-\\x7e]{8,2048}$/.test(window.jsToken) ? window.jsToken : null";
            var tokenJson = await web.ExecuteScriptAsync(script);
            if (!string.Equals(web.Source, page.AbsoluteUri, StringComparison.Ordinal)) { _status.Text = "Provider page changed during session check; retry from its files page."; return; }
            var token = JsonSerializer.Deserialize<string>(tokenJson);
            // Matches the pinned provider helper's printable 8-2048 byte token validation.
            token ??= string.Empty;
            var runId = Guid.NewGuid().ToString("N");
            var runDir = Path.Combine(_outDir, runId); Directory.CreateDirectory(runDir);
            File.WriteAllText(Path.Combine(runDir, "run.json"), JsonSerializer.Serialize(new { runId, startedUtc = DateTimeOffset.UtcNow, transport = "pinned-rclone-terabox-backend", stage = "auth-pending" }));
            _status.Text = checkOnly ? "Checking sign-in only; no transfer or remote write will be started…" : "Checking the fresh session, then running staged disposable transfers…";
            string arguments = checkOnly ? $"--check-only \"{runDir}\"" : $"\"{runDir}\"";
            _worker = new Process { StartInfo = new ProcessStartInfo(_helper, arguments) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
            if (!_worker.Start()) throw new InvalidOperationException();
            _ = _worker.StandardError.ReadToEndAsync(); // Never persist helper stderr, which may contain provider detail.
            var output = PumpOutputAsync(_worker, runDir);
            var resources = SampleResourcesAsync(_worker, runDir, _closing.Token);
            string resumePath = Path.Combine(_outDir, "resume.json");
            string resumePlanPath = Path.Combine(_outDir, "resume-benchmark.json");
            string verifiedPath = Path.Combine(_outDir, "verified-first-stage.json");
            PriorObject? resume = !checkOnly && File.Exists(resumePath) ? JsonSerializer.Deserialize<PriorObject>(File.ReadAllText(resumePath)) : null;
            ResumePlan? resumePlan = !checkOnly && File.Exists(resumePlanPath) ? JsonSerializer.Deserialize<ResumePlan>(File.ReadAllText(resumePlanPath)) : null;
            bool skipVerified1MiB = !checkOnly && File.Exists(verifiedPath);
            string secretJson = JsonSerializer.Serialize(new AuthSession(origin, cookies, token, runId, checkOnly ? [] : FindFailedRunIds(runId), resume, skipVerified1MiB, resumePlan));
            await _worker.StandardInput.WriteLineAsync(secretJson);
            await _worker.StandardInput.FlushAsync();
            secretJson = string.Empty; token = string.Empty; cookies.Clear();
            await _worker.WaitForExitAsync(_closing.Token);
            await output;
            _closing.Cancel();
            await resources;
            bool success = _worker.ExitCode == 0;
            string eventFile = Path.Combine(runDir, "events.jsonl");
            string eventsText = File.Exists(eventFile) ? File.ReadAllText(eventFile) : string.Empty;
            if (resume is not null && eventsText.Contains("\"kind\":\"resume-object-verified-cleaned\"", StringComparison.Ordinal))
            {
                if (File.Exists(resumePath)) File.Delete(resumePath);
                File.WriteAllText(verifiedPath, JsonSerializer.Serialize(new { resume.RunId, resume.Name, resume.Size, resume.Sha256, verified = true }));
            }
            if (resumePlan is not null && eventsText.Contains("\"kind\":\"resume-plan-accepted\"", StringComparison.Ordinal) && File.Exists(resumePlanPath)) File.Delete(resumePlanPath);
            if (success && File.Exists(verifiedPath)) File.Delete(verifiedPath);
            File.WriteAllText(Path.Combine(runDir, "run.json"), JsonSerializer.Serialize(new { runId, startedUtc = DateTimeOffset.UtcNow, endedUtc = DateTimeOffset.UtcNow, success }));
            _status.Text = checkOnly ? (success ? $"Session verified; no transfers. Evidence: {runDir}" : $"Session check failed safely. Evidence: {runDir}") : (success ? $"Benchmark completed. Sanitized evidence: {runDir}" : $"Benchmark stopped safely. Check sanitized evidence: {runDir}");
        }
        catch (OperationCanceledException) { if (!_closed) _status.Text = "Benchmark canceled; only the unique disposable test namespace may contain partial data."; }
        catch { if (!_closed) _status.Text = "Session or benchmark failed safely. No credentials were written to logs."; }
        finally
        {
            _worker = null;
            if (!_closed) { _closing.Dispose(); _closing = new(); _files.IsEnabled = true; _verify.IsEnabled = true; _start.IsEnabled = true; }
        }
    }

    private string[] FindFailedRunIds(string currentRunId)
    {
        var ids = new List<string>();
        foreach (string directory in Directory.EnumerateDirectories(_outDir))
        {
            string id = Path.GetFileName(directory);
            if (id == currentRunId || !Guid.TryParseExact(id, "N", out _)) continue;
            string runFile = Path.Combine(directory, "run.json");
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(runFile));
                if (doc.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False) ids.Add(id);
            }
            catch { }
        }
        return ids.ToArray();
    }

    private static async Task<Dictionary<string, Dictionary<string, string>>> ReadCookiesAsync(CoreWebView2 web)
    {
        var headers = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (string origin in CookieOrigins)
        {
            var routes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string path in ApiRoutes)
            {
                if (path == "/main" && origin != "https://dm.1024terabox.com") continue;
                var all = await web.CookieManager.GetCookiesAsync(origin + path);
                var valid = all.Where(c => (c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow) && !string.IsNullOrWhiteSpace(c.Value)).DistinctBy(c => c.Name).ToArray();
                if (valid.Any(c => c.Name == "ndus")) routes[path] = string.Join("; ", valid.Select(c => c.Name + "=" + c.Value));
            }
            if (routes.Count != 0) headers[origin] = routes;
        }
        await CaptureAsync("https://dm-d.1024terabox.com", "/rest/2.0/pcs/file");
        await CaptureAsync("https://kul-cdata.1024terabox.com", "/rest/2.0/pcs/superfile2");
        await CaptureAsync("https://dm-d.1024terabox.com", "/");
        await CaptureAsync("https://kul-ddata.1024terabox.com", "/");
        return headers;

        async Task CaptureAsync(string origin, string path)
        {
            var all = await web.CookieManager.GetCookiesAsync(origin + path);
            var valid = all.Where(c => (c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow) && !string.IsNullOrWhiteSpace(c.Value)).DistinctBy(c => c.Name).ToArray();
            if (!valid.Any(c => c.Name == "ndus")) return;
            if (!headers.TryGetValue(origin, out var routes)) headers[origin] = routes = new(StringComparer.Ordinal);
            routes[path] = string.Join("; ", valid.Select(c => c.Name + "=" + c.Value));
        }
    }

    private async Task PumpOutputAsync(Process process, string runDir)
    {
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                string kind = doc.RootElement.GetProperty("kind").GetString() ?? "progress";
                string stage = doc.RootElement.TryGetProperty("stage", out var s) ? s.GetString() ?? "" : "";
                string obj = doc.RootElement.TryGetProperty("object", out var o) ? o.GetString() ?? "" : "";
                await Dispatcher.InvokeAsync(() => _status.Text = $"{stage}: {kind} {obj}".Trim());
            }
            catch { await Dispatcher.InvokeAsync(() => _status.Text = "Benchmark is running; detailed sanitized events are being recorded."); }
        }
    }

    private async Task SampleResourcesAsync(Process process, string runDir, CancellationToken ct)
    {
        string file = Path.Combine(runDir, "resources.jsonl");
        using var output = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        TimeSpan previousCpu = TimeSpan.Zero; var previous = Stopwatch.StartNew(); long maxWorkingSet = 0;
        while (!process.HasExited && !ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { break; }
            if (process.HasExited) break;
            process.Refresh(); TimeSpan cpu = process.TotalProcessorTime; long working = process.WorkingSet64; maxWorkingSet = Math.Max(maxWorkingSet, working);
            double cpuPercent = (cpu - previousCpu).TotalMilliseconds / Math.Max(1, previous.Elapsed.TotalMilliseconds) / Environment.ProcessorCount * 100;
            previousCpu = cpu; previous.Restart();
            long profileBytes = 0;
            try { profileBytes = Directory.EnumerateFiles(_profile, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); } catch { }
            await output.WriteLineAsync(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, cpuPercent, workingSetBytes = working, maxWorkingSetBytes = maxWorkingSet, privateProfileDiskBytes = profileBytes, payloadTempDiskBytes = 0 }));
            await output.FlushAsync();
        }
    }

    private void CloseWindow()
    {
        _closed = true; _closing.Cancel();
        try { if (_worker is { HasExited: false }) _worker.Kill(entireProcessTree: true); } catch { }
        _browser.Dispose();
        try { if (Directory.Exists(_profile)) Directory.Delete(_profile, recursive: true); } catch { }
    }
}
