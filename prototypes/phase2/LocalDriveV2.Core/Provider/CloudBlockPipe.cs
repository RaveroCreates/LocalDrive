using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;

namespace LocalDriveV2.Core.Provider;

public static class CloudBlockPipe
{
    public const int ChunkBytes = 256 * 1024;

    public static async Task ServeAsync(string pipeName, BoundedArenaOptions options, Guid volume, ContentObjectKey receipt,
        TeraBoxTransport transport, Action<int, long> report, CancellationToken ct)
    {
        receipt.Validate(ChunkBytes);
        var manifest = await transport.ReadRangeAsync(receipt, 0, (int)receipt.Length, ct).ConfigureAwait(false);
        var mapping = ArenaCloudCheckpoint.ParseVerifiedMapping(manifest.Span, options, volume, receipt);
        var allowed = mapping.Select(entry => entry.Key).ToHashSet();
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        report(0, 0);
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        byte[] request = new byte[36];
        int downloads = 0;
        long downloadedBytes = 0;
        while (!ct.IsCancellationRequested)
        {
            try { await pipe.ReadExactlyAsync(request, ct).ConfigureAwait(false); }
            catch (EndOfStreamException) { return; }
            var key = new ContentObjectKey(Convert.ToHexStringLower(request.AsSpan(0,32)), BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(32)));
            var data = ReadOnlyMemory<byte>.Empty;
            if (key == receipt) data = manifest;
            else if (allowed.Contains(key))
            {
                try
                {
                    data = await transport.ReadRangeAsync(key, 0, ChunkBytes, ct).ConfigureAwait(false);
                    if (data.Length != ChunkBytes || Convert.ToHexStringLower(SHA256.HashData(data.Span)) != key.Sha256)
                        data = ReadOnlyMemory<byte>.Empty;
                }
                catch (IOException) { data = ReadOnlyMemory<byte>.Empty; }
                if (!data.IsEmpty) report(++downloads, downloadedBytes += data.Length);
            }
            await pipe.WriteAsync(data.IsEmpty ? new byte[] { 1 } : new byte[] { 0 }, ct).ConfigureAwait(false);
            if (!data.IsEmpty) await pipe.WriteAsync(data, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<byte[]> FetchAsync(Stream pipe, ContentObjectKey key, CancellationToken ct)
    {
        key.Validate(ChunkBytes);
        var command = new byte[36];
        Convert.FromHexString(key.Sha256).CopyTo(command, 0);
        BinaryPrimitives.WriteInt32LittleEndian(command.AsSpan(32), (int)key.Length);
        await pipe.WriteAsync(command, ct).ConfigureAwait(false);
        var flag = new byte[1];
        await pipe.ReadExactlyAsync(flag, ct).ConfigureAwait(false);
        if (flag[0] != 0) throw new IOException("The mapped cloud object could not be verified");
        var data = new byte[(int)key.Length];
        await pipe.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), key.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new StoreIntegrityException("Cloud pipe content SHA-256 mismatch");
        return data;
    }
}

public sealed class CloudBlockReader : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly ArenaChunkStore _cache;
    private readonly Dictionary<long, ContentObjectKey> _map;
    private readonly Dictionary<long, ContentObjectKey> _resident = new();
    private readonly object _gate = new();
    private readonly long _slots;
    private bool _pipeFaulted;

    private CloudBlockReader(NamedPipeClientStream pipe, ArenaChunkStore cache, (long Index, ContentObjectKey Key)[] mapping, long slots)
    {
        _pipe = pipe;
        _cache = cache;
        _map = mapping.ToDictionary(entry => entry.Index, entry => entry.Key);
        _slots = slots;
    }

    public long AllocatedBytes => _cache.AllocatedBytes;
    public int MappedChunks => _map.Count;

    public static async Task<CloudBlockReader> OpenFreshAsync(string pipeName, uint serverProcessId, BoundedArenaOptions options, Guid volume, ContentObjectKey receipt)
    {
        if (Directory.Exists(options.DirectoryPath) || File.Exists(options.DirectoryPath)) throw new IOException("Cloud mount requires a fresh cache directory");
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint actualPid) || actualPid != serverProcessId)
                throw new IOException("Cloud pipe does not belong to the selected sign-in process");
            var manifest = await CloudBlockPipe.FetchAsync(pipe, receipt, deadline.Token).ConfigureAwait(false);
            var mapping = ArenaCloudCheckpoint.ParseVerifiedMapping(manifest, options, volume, receipt);
            long slots = Math.Min(BoundedArena.ComputeLayout(options).SlotCount - 1, options.LogicalCapacityBytes / options.ChunkBytes);
            if (slots < 1) throw new StoreCapacityException("No reusable cloud cache slots");
            var cache = await ArenaChunkStore.CreateAsync(options).ConfigureAwait(false);
            return new CloudBlockReader(pipe, cache, mapping, slots);
        }
        catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    public void ReadWithinChunk(long index, int offset, Span<byte> output)
    {
        if (offset < 0 || output.Length > CloudBlockPipe.ChunkBytes - offset) throw new ArgumentOutOfRangeException(nameof(offset));
        lock (_gate)
        {
            if (!_map.TryGetValue(index, out var key)) { output.Clear(); return; }
            long slot = index % _slots;
            if (_resident.TryGetValue(slot, out var current) && current == key)
            {
                _cache.ReadWithinChunk(slot, offset, output);
                return;
            }
            if (_pipeFaulted) throw new IOException("Cloud data pipe is unavailable");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(74));
            byte[] bytes;
            try { bytes = CloudBlockPipe.FetchAsync(_pipe, key, deadline.Token).GetAwaiter().GetResult(); }
            catch (Exception error) when (error is EndOfStreamException or OperationCanceledException or StoreIntegrityException)
            {
                _pipeFaulted = true;
                throw;
            }
            _cache.WriteChunk(slot, bytes);
            _resident[slot] = key;
            bytes.AsSpan(offset, output.Length).CopyTo(output);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _cache.DisposeAsync().ConfigureAwait(false);
    }
}
