using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalDriveV2.Core.Provider;

/// <summary>Bounded, private-pipe client for the pinned TeraBox helper. It never opens a network connection itself.</summary>
public sealed class TeraBoxTransport : IObjectTransport, IAsyncDisposable
{
    private const int ProtocolVersion = 2, MaxControl = 64 * 1024, MaxChunk = 16 * 1024 * 1024;
    public const string DownloadOrigin = "https://dm-d.terabox.com";
    public const string RegionalDeliveryOrigin = "https://kul-ddata.1024terabox.com";
    public const string RegionalDownloadOrigin = "https://dm-d.1024terabox.com";
    public const string UploadOrigin = "https://kul-cdata.1024terabox.com";
    public const string UploadRoute = "/rest/2.0/pcs/superfile2";
    public const string UploadLocatorRoute = "/rest/2.0/pcs/file";
    public static bool IsSupportedOrigin(string origin) => origin is "https://www.terabox.com" or "https://terabox.com"
        or "https://www.1024terabox.com" or "https://1024terabox.com" or "https://dm.1024terabox.com";
    private readonly Process _helper;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _admission = new(1, 1);
    private int _requestId;
    private bool _disposed;

    private TeraBoxTransport(Process helper)
    {
        _helper = helper;
        _input = helper.StandardOutput.BaseStream;
        _output = helper.StandardInput.BaseStream;
    }

    public static async Task<TeraBoxTransport> StartAsync(string helperPath, string runId, string volumeId,
        string domain, IReadOnlyDictionary<string, Dictionary<string, string>> cookies, CancellationToken ct = default, bool disposableFixture = false, string? uploadToken = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(helperPath) || !Path.IsPathFullyQualified(helperPath) ||
            helperPath.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(helperPath))
            throw new ArgumentException("Use the trusted local helper executable's absolute path", nameof(helperPath));
        new ObjectOwnership(runId, volumeId, "init").Validate();
        if (!IsSupportedOrigin(domain))
            throw new ArgumentException("Only an approved TeraBox HTTPS origin is allowed", nameof(domain));
        if (cookies.Count > 9 || !cookies.TryGetValue(domain, out var first) || !first.ContainsKey("/api/check/login"))
            throw new ArgumentException("No credentials were captured for the selected TeraBox API route", nameof(cookies));
        foreach (var (origin, routes) in cookies)
        {
            if ((!IsSupportedOrigin(origin) && origin != UploadOrigin && origin is not (DownloadOrigin or RegionalDownloadOrigin or RegionalDeliveryOrigin)) ||
                (origin is DownloadOrigin or RegionalDownloadOrigin or RegionalDeliveryOrigin && routes.Keys.Any(path =>
                    path != "/" && !(domain == "https://dm.1024terabox.com" && origin == RegionalDownloadOrigin && path == UploadLocatorRoute))) ||
                (origin == UploadOrigin && routes.Keys.Any(path => path != UploadRoute)) || routes.Any(entry =>
                    (entry.Key == "/main" ? origin != "https://dm.1024terabox.com" : entry.Key is not ("/" or "/api/check/login" or "/api/list" or "/api/filemetas" or "/api/create" or "/api/precreate" or "/rest/2.0/pcs/file" or "/rest/2.0/pcs/superfile2" or "/api/home/info" or "/api/download")) ||
                string.IsNullOrEmpty(entry.Value) || System.Text.Encoding.UTF8.GetByteCount(entry.Value) > 8192 || entry.Value.Any(char.IsControl)))
                throw new ArgumentException("Invalid local credential scope or format", nameof(cookies));
        }
        var init = JsonSerializer.SerializeToUtf8Bytes(new { runId, volumeId, origin = domain, cookies, disposableFixture, uploadToken });
        try
        {
            if (init.Length > MaxControl) throw new ArgumentOutOfRangeException(nameof(cookies));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var psi = new ProcessStartInfo { FileName = helperPath, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            var process = Process.Start(psi) ?? throw new InvalidOperationException("Unable to start TeraBox helper");
            var transport = new TeraBoxTransport(process);
            try
            {
                await transport.SendAsync(1, init, 1, deadline.Token).ConfigureAwait(false);
                var initReply = await transport.ReceiveAsync(1, 1, 1, deadline.Token).ConfigureAwait(false);
                if (initReply.Length != 1) throw new TeraBoxSignInException(7);
                if (initReply[0] != 0) throw new TeraBoxSignInException(initReply[0]);
                return transport;
            }
            catch { await transport.DisposeAsync().ConfigureAwait(false); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(init); }
    }

    public async Task<ReadOnlyMemory<byte>> ReadRangeAsync(ContentObjectKey key, long offset, int length, CancellationToken ct = default)
    {
        try { return await ReadRangeOnceAsync(key, offset, length, ct).ConfigureAwait(false); }
        catch (TeraBoxReadException error) when (error.Code is 25 or 28 or 30 or 31 or 32 or 38 && !ct.IsCancellationRequested)
        {
            // A new helper request resolves fresh metadata and signed links. Never replay an expired URL.
            return await ReadRangeOnceAsync(key, offset, length, ct).ConfigureAwait(false);
        }
    }

    private async Task<ReadOnlyMemory<byte>> ReadRangeOnceAsync(ContentObjectKey key, long offset, int length, CancellationToken ct)
    {
        key.Validate(MaxChunk);
        if (offset < 0 || length <= 0 || offset > key.Length || length > MaxChunk || length > key.Length - offset) throw new ArgumentOutOfRangeException(nameof(length));
        var payload = BuildControl(key, offset, length);
        byte[] response;
        try { response = await RoundTripAsync(2, payload, Math.Max(768, length + 9), ct).ConfigureAwait(false); }
        catch (IOException error) { throw new CloudReadException(CloudReadFailure.Protocol, error); }
        if (response.Length > 0 && response[0] != 0)
            throw new TeraBoxReadException(response[0], ReadSafeTrace(response));
        if (response.Length < 9 || response[0] != 0) throw new CloudReadException(CloudReadFailure.Protocol);
        var returnedOffset = BinaryPrimitives.ReadInt64LittleEndian(response.AsSpan(1, 8));
        if (returnedOffset != offset) throw new CloudReadException(CloudReadFailure.Protocol);
        if (response.Length - 9 != length) throw new CloudReadException(CloudReadFailure.Length);
        return response.AsMemory(9);
    }

    public Task PutAsync(ContentObjectKey key, ReadOnlyMemory<byte> content, CancellationToken ct = default) => TransferAsync(3, key, content, ct);

    public Task VerifyUploadedAsync(ContentObjectKey key, ReadOnlyMemory<byte> expected, CancellationToken ct = default) => TransferAsync(5, key, expected, ct);

    private async Task TransferAsync(byte op, ContentObjectKey key, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        key.Validate(256 * 1024);
        if (content.Length != key.Length || !string.Equals(Convert.ToHexString(SHA256.HashData(content.Span)), key.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Upload bytes do not match the content key", nameof(content));
        var request = new byte[64 + content.Length];
        System.Text.Encoding.ASCII.GetBytes(key.Sha256.ToLowerInvariant(), request);
        content.CopyTo(request.AsMemory(64));
        var reply = await RoundTripAsync(op, request, 768, ct).ConfigureAwait(false);
        if (reply.Length > 1 && (reply[0] is 13 or 21 or >= 29 and <= 33))
        {
            if (ReadSafeTrace(reply) is { } trace) throw new TeraBoxWriteException(reply[0], trace);
        }
        if (reply.Length > 1 && reply[0] is 14 or 22)
        {
            string host = System.Text.Encoding.ASCII.GetString(reply.AsSpan(1));
            if (Uri.CheckHostName(host) == UriHostNameType.Dns && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                throw new TeraBoxWriteException(reply[0], host);
        }
        if (reply.Length != 1 || reply[0] != 0) throw new TeraBoxWriteException(reply.Length == 1 ? reply[0] : (byte)0);
    }

    public Task DeleteUnreferencedAsync(ContentObjectKey key, ObjectOwnership ownership, CancellationToken ct = default) =>
        throw new NotSupportedException("TeraBox transport is read-only; delete is deliberately disabled");

    private static string? ReadSafeTrace(byte[] response)
    {
        if (response.Length < 2 || response.Length > 768) return null;
        string trace = System.Text.Encoding.ASCII.GetString(response.AsSpan(1));
        return trace.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '/' or '[' or ']' or ' ' or ';' or '>') ? trace : null;
    }

    private async Task<byte[]> RoundTripAsync(byte type, byte[] payload, int responseLimit, CancellationToken ct)
    {
        if (!await _admission.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
            throw new TimeoutException("TeraBox helper admission deadline exceeded");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(35));
            var requestId = unchecked((uint)++_requestId);
            try
            {
                await SendAsync(type, payload, requestId, deadline.Token).ConfigureAwait(false);
                return await ReceiveAsync(responseLimit, type, requestId, deadline.Token).ConfigureAwait(false);
            }
            catch { StopHelper(); throw; }
        }
        finally { _admission.Release(); }
    }

    private async Task SendAsync(byte type, byte[] payload, uint requestId, CancellationToken ct)
    {
        if (payload.Length > (type is 3 or 5 ? 256 * 1024 + 64 : MaxControl)) throw new ArgumentOutOfRangeException(nameof(payload));
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x3156424C); BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), ProtocolVersion);
        header[6] = type; BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), requestId);
        await _output.WriteAsync(header, ct).ConfigureAwait(false); await _output.WriteAsync(payload, ct).ConfigureAwait(false); await _output.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<byte[]> ReceiveAsync(int limit, byte expectedType, uint expectedRequestId, CancellationToken ct)
    {
        var header = new byte[16]; await ReadExactlyAsync(_input, header, ct).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x3156424C || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != ProtocolVersion || header[6] != expectedType || header[7] != 0 || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12)) != expectedRequestId) throw new IOException("Malformed helper frame");
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)); if (length > limit || length > MaxChunk + MaxControl) throw new IOException("Helper frame exceeds bound");
        var data = new byte[checked((int)length)]; await ReadExactlyAsync(_input, data, ct).ConfigureAwait(false); return data;
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    { var read = 0; while (read < buffer.Length) { var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false); if (n == 0) throw new EndOfStreamException("TeraBox helper exited"); read += n; } }
    private static byte[] BuildControl(ContentObjectKey key, long offset, int length) =>
        System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{key.Sha256}\n{key.Length}\n{offset}\n{length}"));

    private void StopHelper()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (!_helper.HasExited) _helper.Kill(); }
        catch (InvalidOperationException) { }
        finally { _helper.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _admission.WaitAsync().ConfigureAwait(false);
        try { StopHelper(); }
        finally { _admission.Release(); }
    }
}

public sealed class TeraBoxWriteException(byte code, string? host = null) : IOException(code switch
{
    11 => "TeraBox did not create or confirm the disposable directory.",
    12 => "TeraBox refused the exact pre-upload metadata lookup.",
    13 => "TeraBox locateupload failed before object submission." + (host is null ? "" : " " + host),
    14 => $"V1 returned a transfer host outside the approved same-origin policy{(host is null ? "" : ": " + host)}. No credentials were forwarded.",
    15 => "The V1 backend did not obtain its upload token.",
    16 => "TeraBox did not precreate the binary object.",
    17 => "TeraBox rejected the upload part or returned a different MD5.",
    18 => "TeraBox did not finish immutable object creation with the expected MD5.",
    19 => "TeraBox did not return exact metadata after object creation.",
    20 => "The V1 backend could not open the uploaded object for readback.",
    21 => "The uploaded object failed readback length or SHA-256 verification." + (host is null ? "" : " " + host),
    22 => $"The V1 backend returned an unapproved download URL{(host is null ? "" : ": " + host)}. No download was attempted.",
    23 => "The V1 backend tried a route outside the transfer policy.",
    24 => "The browser provided no matching cookie for a required transfer route.",
    25 => "The V1 backend could not reach a required transfer route.",
    26 => "The V1 backend exceeded the transfer request budget.",
    27 => "TeraBox refused a required transfer route (HTTP 403).",
    28 => "TeraBox rate-limited a required transfer route (HTTP 429).",
    29 => "The V1 upload-token page redirected outside the approved HTTPS routes." + (host is null ? "" : " " + host),
    30 => "The approved download host refused the signed link (HTTP 403); the browser had no matching download cookie.",
    31 => "The approved download host refused the signed link (HTTP 403) even with its own browser cookie.",
    32 => "The initial download returned HTTP 403, and V1's signed-download API did not issue a validated link for the exact object. " + host,
    33 => "The signed download returned an unsupported response. " + host,
    _ => "The helper refused the binary upload request."
})
{
    public byte Code { get; } = code;
}

public sealed class TeraBoxReadException(byte code, string? trace = null) : IOException((code switch
{
    2 => "The fixture metadata points to an unapproved download host. No download was attempted.",
    3 => "TeraBox did not return matching metadata for the exact fixture path. No file bytes were accepted.",
    19 => "TeraBox did not return the expected path and size for the requested checkpoint object.",
    21 => "The fetched checkpoint object did not match its expected length or SHA-256.",
    32 => "The initial download returned HTTP 403 and the V1 fallback did not return a validated link.",
    34 => "The provider download deadline elapsed.",
    35 => "The provider response did not match the expected length.",
    36 => "The provider response did not match the expected SHA-256.",
    37 => "The provider rejected download authentication.",
    _ => "The checkpoint object read failed. No file bytes were accepted."
}) + (trace is null ? "" : " " + trace))
{
    public byte Code { get; } = code;
    internal CloudReadFailure Reason => Code switch
    {
        1 or 2 or 3 or 14 or 19 or 22 or 23 => CloudReadFailure.Rejected,
        24 or 37 => CloudReadFailure.Authentication,
        34 => CloudReadFailure.Timeout,
        35 => CloudReadFailure.Length,
        21 or 36 => CloudReadFailure.Hash,
        _ => CloudReadFailure.Provider
    };
}

public sealed class TeraBoxSignInException(byte code) : IOException(code switch
{
    1 => "The helper rejected the local sign-in request. Reopen the sign-in window.",
    2 => "The helper could not reach TeraBox. Check your network or proxy requirements.",
    3 => "TeraBox rejected the browser session. Return to your TeraBox files, then try again.",
    4 => "TeraBox refused the helper request (HTTP 403).",
    5 => "TeraBox is rate-limiting sign-in checks (HTTP 429). Wait before retrying.",
    6 => "TeraBox requires an additional sign-in challenge that this helper does not support.",
    8 => "TeraBox chose a sign-in route that has no matching approved browser session. No credentials were forwarded.",
    9 => "TeraBox accepted login but rejected the read-only check for access to the top-level folder.",
    _ => "The helper received an unsupported TeraBox sign-in response. No session was accepted."
});
