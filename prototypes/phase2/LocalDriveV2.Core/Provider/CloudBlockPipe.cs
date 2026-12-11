using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;

namespace LocalDriveV2.Core.Provider;

internal enum CloudReadFailure : byte { Rejected = 1, Authentication, Provider, Timeout, Length, Hash, Protocol }

internal sealed class CloudReadException(CloudReadFailure reason, Exception? inner = null)
    : IOException($"Cloud mapped read failed: {reason}", inner)
{
    public CloudReadFailure Reason { get; } = reason;
}

internal sealed class CloudPutRejectedException(string reason) : IOException(reason);

public static class CloudBlockPipe
{
    public const int ChunkBytes = 256 * 1024;

    public static async Task ServeAsync(string pipeName, BoundedArenaOptions options, Guid volume, ContentObjectKey receipt,
        IObjectTransport transport, Action<int, long> report, CancellationToken ct, bool writable = false)
    {
        receipt.Validate(ChunkBytes);
        var manifest = await transport.ReadRangeAsync(receipt, 0, (int)receipt.Length, ct).ConfigureAwait(false);
        var mapping = ArenaCloudCheckpoint.ParseVerifiedMapping(manifest.Span, options, volume, receipt);
        var allowed = mapping.Select(entry => entry.Key).ToHashSet();
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        report(0, 0);
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        byte[] request = new byte[37];
        int downloads = 0;
        long downloadedBytes = 0;
        while (!ct.IsCancellationRequested)
        {
            try { await pipe.ReadExactlyAsync(request, ct).ConfigureAwait(false); }
            catch (EndOfStreamException) { return; }
            var key = new ContentObjectKey(Convert.ToHexStringLower(request.AsSpan(0,32)), BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(32)));
            if (request[36] is 1 or 2)
            {
                key.Validate(ChunkBytes);
                byte[] body = new byte[(int)key.Length];
                await pipe.ReadExactlyAsync(body, ct).ConfigureAwait(false);
                bool commit = request[36] == 2;
                bool accepted = false;
                string failure = "Cloud write not enabled";
                if (writable)
                {
                    try
                    {
                        if (commit)
                        {
                            var entries = ArenaCloudCheckpoint.ParseVerifiedMapping(body, options, volume, key);
                            if (entries.Any(entry => !allowed.Contains(entry.Key))) throw new StoreIntegrityException("Checkpoint references an unverified chunk");
                        }
                        else if (key.Length != ChunkBytes) throw new StoreIntegrityException("Expected a complete dirty chunk");
                        await transport.PutAsync(key, body, ct).ConfigureAwait(false);
                        allowed.Add(key);
                        accepted = true;
                    }
                    catch (TeraBoxWriteException error)
                    {
                        failure = $"Provider rejected cloud PUT (code {error.Code})";
                        CallbackTrace.Publication("cloud_put_failure", $"commit={commit} code={error.Code} {error.Message}");
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        failure = "Cloud PUT timed out";
                        CallbackTrace.Publication("cloud_put_failure", $"commit={commit} error=Timeout");
                    }
                    catch (TimeoutException)
                    {
                        failure = "Cloud PUT timed out";
                        CallbackTrace.Publication("cloud_put_failure", $"commit={commit} error=Timeout");
                    }
                    catch (IOException error)
                    {
                        failure = error is StoreIntegrityException ? "Cloud checkpoint validation failed" : "Cloud provider I/O failed";
                        CallbackTrace.Publication("cloud_put_failure", $"commit={commit} error={error.GetType().Name}");
                    }
                    catch (ArgumentException error)
                    {
                        failure = "Cloud payload or metadata was rejected";
                        if (CallbackTrace.PublicationEnabled) CallbackTrace.Publication("cloud_put_failure", $"commit={commit} error={error.GetType().Name}");
                    }
                    if (accepted && CallbackTrace.PublicationEnabled)
                        CallbackTrace.Publication("cloud_put_accepted", $"commit={commit} length={key.Length}");
                }
                var reply = accepted ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(failure);
                var length = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(length, reply.Length);
                await pipe.WriteAsync(length, ct).ConfigureAwait(false);
                if (reply.Length > 0) await pipe.WriteAsync(reply, ct).ConfigureAwait(false);
                continue;
            }
            if (request[36] != 0) throw new IOException("Unsupported cloud block pipe operation");
            byte status = (byte)CloudReadFailure.Rejected;
            var data = ReadOnlyMemory<byte>.Empty;
            if (key == receipt) { data = manifest; status = 0; }
            else if (allowed.Contains(key))
            {
                try
                {
                    data = await transport.ReadRangeAsync(key, 0, ChunkBytes, ct).ConfigureAwait(false);
                    status = data.Length != ChunkBytes ? (byte)CloudReadFailure.Length :
                        Convert.ToHexStringLower(SHA256.HashData(data.Span)) != key.Sha256 ? (byte)CloudReadFailure.Hash : (byte)0;
                }
                catch (TeraBoxReadException error)
                {
                    status = (byte)error.Reason;
                    CallbackTrace.Publication("cloud_read_provider_failure", $"key={key.Sha256} code={error.Code} {error.Message}");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { status = (byte)CloudReadFailure.Timeout; }
                catch (TimeoutException) { status = (byte)CloudReadFailure.Timeout; }
                catch (UnauthorizedAccessException) { status = (byte)CloudReadFailure.Authentication; }
                catch (CloudReadException error) { status = (byte)error.Reason; }
                catch (ObjectDisposedException) { status = (byte)CloudReadFailure.Protocol; }
                catch (IOException) { status = (byte)CloudReadFailure.Provider; }
                if (status == 0) report(++downloads, downloadedBytes += data.Length);
            }
            CallbackTrace.Publication(status == 0 ? "cloud_read_ack" : "cloud_read_failure", $"key={key.Sha256} status={(CloudReadFailure)status}");
            await pipe.WriteAsync(new[] { status }, ct).ConfigureAwait(false);
            if (status == 0) await pipe.WriteAsync(data, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<byte[]> FetchAsync(Stream pipe, ContentObjectKey key, CancellationToken ct)
    {
        await pipe.WriteAsync(Command(key, 0), ct).ConfigureAwait(false);
        var flag = new byte[1];
        await pipe.ReadExactlyAsync(flag, ct).ConfigureAwait(false);
        if (flag[0] != 0)
            throw new CloudReadException(Enum.IsDefined((CloudReadFailure)flag[0]) ? (CloudReadFailure)flag[0] : CloudReadFailure.Protocol);
        var data = new byte[(int)key.Length];
        await pipe.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), key.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new CloudReadException(CloudReadFailure.Hash, new StoreIntegrityException("Cloud pipe payload SHA-256 mismatch"));
        return data;
    }

    internal static async Task PutAsync(Stream pipe, ContentObjectKey key, byte[] bytes, bool commit, CancellationToken ct)
    {
        if (key.Length != bytes.Length) throw new ArgumentException("Cloud object payload length mismatch");
        await pipe.WriteAsync(Command(key, commit ? (byte)2 : (byte)1), ct).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        var ack = new byte[4];
        await pipe.ReadExactlyAsync(ack, ct).ConfigureAwait(false);
        int count = BinaryPrimitives.ReadInt32LittleEndian(ack);
        if (count < 0 || count > 2048) throw new StoreIntegrityException("Invalid cloud publication response");
        if (count == 0) return;
        var reason = new byte[count];
        await pipe.ReadExactlyAsync(reason, ct).ConfigureAwait(false);
        var message = Encoding.UTF8.GetString(reason);
        throw new CloudPutRejectedException(message);
    }

    private static byte[] Command(ContentObjectKey key, byte op)
    {
        key.Validate(ChunkBytes);
        var command = new byte[37];
        Convert.FromHexString(key.Sha256).CopyTo(command, 0);
        BinaryPrimitives.WriteInt32LittleEndian(command.AsSpan(32), (int)key.Length);
        command[36] = op;
        return command;
    }
}

public sealed class CloudBlockReader : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly ArenaChunkStore _cache;
    private Dictionary<long, ContentObjectKey> _map;
    private readonly Dictionary<long, ContentObjectKey> _resident = new();
    private readonly object _gate = new();
    private readonly object _pipeGate = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _syncSignal = new(0, 1);
    private readonly CancellationTokenSource _syncStop = new();
    private readonly long _slots;
    private Task? _syncWorker;
    private IOException? _syncError;
    private bool _pipeFaulted;
    private readonly bool _writable;
    private readonly BoundedArenaOptions _options;
    private readonly Guid _volume;
    private long _baseSequence;
    private ContentObjectKey _baseReceipt;
    private readonly HashSet<long> _dirty;
    private readonly Dictionary<long, long> _dirtyVersions = new();
    private long _acceptedWriteSequence;
    private long _publishedWriteSequence;
    private bool _closing;
    private const int WritableCleanSlots = 16;
    private readonly (long Index, ContentObjectKey? Key, byte[]? Data)[] _clean = new (long, ContentObjectKey?, byte[]?)[WritableCleanSlots];

    private CloudBlockReader(NamedPipeClientStream pipe, ArenaChunkStore cache, (long Index, ContentObjectKey Key)[] mapping, long slots,
        BoundedArenaOptions options, Guid volume, long baseSequence, ContentObjectKey baseReceipt, bool writable)
    {
        _pipe = pipe;
        _cache = cache;
        _map = mapping.ToDictionary(entry => entry.Index, entry => entry.Key);
        _slots = slots;
        _options = options;
        _volume = volume;
        _baseSequence = baseSequence;
        _baseReceipt = baseReceipt;
        _writable = writable;
        _dirty = new();
        foreach (var (index, hash) in cache.GetMappedChunks())
        {
            if (_map.TryGetValue(index, out var baseKey) && baseKey.Sha256 == hash) cache.RemoveChunk(index, hash);
            else _dirty.Add(index);
        }
        if (CallbackTrace.PublicationEnabled)
            CallbackTrace.Publication("cloud_open", $"writable={writable} resumed_dirty={_dirty.Count}");
        if (writable) _syncWorker = Task.Run(SyncLoopAsync);
    }

    public long AllocatedBytes => _cache.AllocatedBytes;
    public int MappedChunks => _map.Count;
    public int PendingChunkCount { get { lock (_gate) return _dirty.Count; } }
    public ContentObjectKey BaseReceipt { get { lock (_gate) return _baseReceipt; } }
    public bool Writable => _writable;

    public (long Occupied, long? Dirty, long? FreeDirty)? TryCallbackOccupancy()
    {
        if (!Monitor.TryEnter(_gate)) return null;
        try
        {
            if (!_writable) return ((long)_resident.Count * CloudBlockPipe.ChunkBytes, null, null);
            return ((long)_dirty.Count * CloudBlockPipe.ChunkBytes, _dirty.Count, _slots - _dirty.Count);
        }
        finally { Monitor.Exit(_gate); }
    }

    public static async Task<CloudBlockReader> OpenFreshAsync(string pipeName, uint serverProcessId, BoundedArenaOptions options, Guid volume, ContentObjectKey receipt,
        bool writable = false, bool resume = false)
    {
        if (!resume && (Directory.Exists(options.DirectoryPath) || File.Exists(options.DirectoryPath))) throw new IOException("Cloud mount requires a fresh cache directory");
        if (resume && !writable) throw new ArgumentException("Only dirty overlays can be resumed");
        if (resume) receipt = ReadBoundReceipt(options, volume);
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint actualPid) || actualPid != serverProcessId)
                throw new IOException("Cloud pipe does not belong to the selected sign-in process");
            var manifest = await CloudBlockPipe.FetchAsync(pipe, receipt, deadline.Token).ConfigureAwait(false);
            var mapping = ArenaCloudCheckpoint.ParseVerifiedMapping(manifest, options, volume, receipt);
            var cacheOptions = writable ? options with { BudgetBytes = checked(options.BudgetBytes - 64 * 1024) } : options;
            long slots = Math.Min(BoundedArena.ComputeLayout(cacheOptions).SlotCount - 1, options.LogicalCapacityBytes / options.ChunkBytes);
            if (slots < 1) throw new StoreCapacityException("No reusable cloud cache slots");
            if (writable) BindOverlay(options, volume, receipt, resume);
            var cache = resume ? await ArenaChunkStore.OpenAsync(cacheOptions).ConfigureAwait(false) : await ArenaChunkStore.CreateAsync(cacheOptions).ConfigureAwait(false);
            return new CloudBlockReader(pipe, cache, mapping, slots, options, volume, BinaryPrimitives.ReadInt64LittleEndian(manifest.AsSpan(32)), receipt, writable);
        }
        catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public static ContentObjectKey ReadBoundReceipt(BoundedArenaOptions options, Guid volume)
    {
        string path = options.DirectoryPath + ".cloud-base";
        string pending = path + ".pending";
        var binding = ReadBinding(File.Exists(pending) ? pending : path);
        if (binding.Volume != volume || binding.BudgetBytes != options.BudgetBytes || binding.LogicalCapacityBytes != options.LogicalCapacityBytes)
            throw new StoreIntegrityException("Dirty overlay binding differs from this volume or geometry");
        binding.Receipt.Validate(CloudBlockPipe.ChunkBytes);
        return binding.Receipt;
    }

    private static void BindOverlay(BoundedArenaOptions options, Guid volume, ContentObjectKey receipt, bool resume)
    {
        string path = options.DirectoryPath + ".cloud-base";
        string pending = path + ".pending";
        if (!resume)
        {
            if (File.Exists(path) || File.Exists(pending) || File.Exists(options.DirectoryPath + ".cloud-receipt.json"))
                throw new IOException("Cloud overlay sidecar already exists; use its enrolled cache or a new path");
            PersistBinding(options, volume, receipt);
            return;
        }
        var binding = ReadBinding(File.Exists(pending) ? pending : path);
        if (binding.Volume != volume || binding.BudgetBytes != options.BudgetBytes || binding.LogicalCapacityBytes != options.LogicalCapacityBytes || !binding.Receipt.Equals(receipt))
            throw new StoreIntegrityException("Dirty overlay binding differs from this base checkpoint");
        if (File.Exists(pending)) File.Move(pending, path, overwrite: true);
    }

    private static OverlayBinding ReadBinding(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > 4096) throw new StoreIntegrityException("Dirty overlay binding size is invalid");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return JsonSerializer.Deserialize<OverlayBinding>(bytes)
            ?? throw new StoreIntegrityException("Dirty overlay binding is invalid");
    }

    private static void PersistBinding(BoundedArenaOptions options, Guid volume, ContentObjectKey receipt)
    {
        string path = options.DirectoryPath + ".cloud-base";
        string pending = path + ".pending";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new OverlayBinding(volume, receipt, options.BudgetBytes, options.LogicalCapacityBytes));
        if (File.Exists(pending))
        {
            if (!File.ReadAllBytes(pending).AsSpan().SequenceEqual(bytes))
                throw new StoreIntegrityException("Pending cloud receipt conflicts with the verified publication");
        }
        else
        {
            using var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            output.Write(bytes);
            output.Flush(true);
        }
        File.Move(pending, path, overwrite: true);
    }

    private sealed record OverlayBinding(Guid Volume, ContentObjectKey Receipt, long BudgetBytes, long LogicalCapacityBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    public void ReadWithinChunk(long index, int offset, Span<byte> output)
    {
        if (offset < 0 || output.Length > CloudBlockPipe.ChunkBytes - offset) throw new ArgumentOutOfRangeException(nameof(offset));
        lock (_gate)
        {
            if (_writable)
            {
                if (_dirty.Contains(index)) _cache.ReadWithinChunk(index, offset, output);
                else if (!_map.TryGetValue(index, out var original)) output.Clear();
                else GetCleanChunk(index, original).AsSpan(offset, output.Length).CopyTo(output);
                return;
            }
            if (!_map.TryGetValue(index, out var key)) { output.Clear(); return; }
            long slot = index % _slots;
            if (_resident.TryGetValue(slot, out var current) && current == key)
            {
                _cache.ReadWithinChunk(slot, offset, output);
                return;
            }
            var bytes = Fetch(key);
            _cache.WriteChunk(slot, bytes);
            _resident[slot] = key;
            bytes.AsSpan(offset, output.Length).CopyTo(output);
        }
    }

    public void WriteWithinChunk(long index, int offset, ReadOnlySpan<byte> source, bool fua = false)
    {
        if (!_writable) throw new NotSupportedException("Read-only cloud volume");
        if (offset < 0 || source.IsEmpty || source.Length > CloudBlockPipe.ChunkBytes - offset) throw new ArgumentOutOfRangeException(nameof(offset));
        lock (_gate)
        {
            long waitStarted = 0;
            while (true)
            {
                if (_closing) throw new IOException("Cloud volume is shutting down; write not accepted");
                if (_dirty.Contains(index) || _dirty.Count < _slots) break;
                if (_syncError is { } error) throw new IOException("Cloud sync failed; dirty data remains in the local arena", error);
                SignalSync();
                if (waitStarted == 0) waitStarted = Stopwatch.GetTimestamp();
                var remaining = TimeSpan.FromSeconds(90) - Stopwatch.GetElapsedTime(waitStarted);
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Waiting for cloud cache space exceeded 90 seconds; dirty data remains local");
                CallbackTrace.Publication("writer_wait", $"index={index} dirty_slots={_dirty.Count}/{_slots}");
                using var wait = CallbackTrace.Measure(CallbackTrace.Phase.SyncWait);
                Monitor.Wait(_gate, remaining); // Release the gate while the worker publishes and reclaims.
                CallbackTrace.Publication("writer_wake", $"index={index} dirty_slots={_dirty.Count}/{_slots}");
            }
            if (_dirty.Contains(index)) _cache.WriteWithinChunk(index, offset, source);
            else
            {
                var chunk = _map.TryGetValue(index, out var key) ? GetCleanChunk(index, key).ToArray() : new byte[CloudBlockPipe.ChunkBytes];
                source.CopyTo(chunk.AsSpan(offset));
                _cache.WriteChunk(index, chunk);
                _dirty.Add(index);
            }
            long accepted = checked(++_acceptedWriteSequence);
            _dirtyVersions[index] = accepted;
            if (CallbackTrace.PublicationEnabled)
                CallbackTrace.Publication("device_write_accepted", $"index={index} offset={offset} bytes={source.Length} fua={fua} accepted={accepted} dirty_slots={_dirty.Count}/{_slots}");
            SignalSync();
        }
    }

    // Device flush means both local WAL durability and a verified remote root receipt.
    public void FlushDurable()
    {
        if (!_writable) return;
        PublishThrough(closeWrites: false);
    }

    public ContentObjectKey Publish() => PublishThrough(closeWrites: false);

    // Called after the device dispatcher has stopped; don't cancel in-flight publication.
    public ContentObjectKey PublishAtShutdown() => PublishThrough(closeWrites: true);

    private ContentObjectKey PublishThrough(bool closeWrites)
    {
        long target;
        lock (_gate)
        {
            if (closeWrites)
            {
                _closing = true;
                Monitor.PulseAll(_gate);
            }
            target = _acceptedWriteSequence;
            if (CallbackTrace.PublicationEnabled)
                CallbackTrace.Publication(closeWrites ? "shutdown_target" : "flush_target", $"accepted_through={target}");
            _cache.FlushDurable();
        }
        using var wait = CallbackTrace.Measure(CallbackTrace.Phase.SyncWait);
        SyncNowAsync(CancellationToken.None).GetAwaiter().GetResult();
        lock (_gate)
        {
            if (_publishedWriteSequence < target || (closeWrites && _dirty.Count != 0))
                throw new IOException("Cloud publication did not cover its durability boundary; pending data remains local");
            if (CallbackTrace.PublicationEnabled)
                CallbackTrace.Publication(closeWrites ? "shutdown_receipt" : "flush_receipt",
                    $"target={target} published_through={_publishedWriteSequence} receipt={_baseReceipt.Sha256}/{_baseReceipt.Length}");
            return _baseReceipt;
        }
    }

    public Task<ContentObjectKey> SyncNowAsync(CancellationToken ct) => SyncNowAsync(ct, background: false);

    private async Task<ContentObjectKey> SyncNowAsync(CancellationToken ct, bool background)
    {
        if (!_writable) throw new NotSupportedException("Read-only cloud volume");
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (long Index, string Hash, byte[] Data, long Version)[] snapshot;
            Dictionary<long, string> merged;
            long sequence;
            long acceptedThrough;
            lock (_gate)
            {
                if (background && (_closing || _syncError is not null)) return _baseReceipt;
                _cache.FlushDurable();
                sequence = checked(_baseSequence + _cache.Sequence);
                acceptedThrough = _acceptedWriteSequence;
                merged = _map.ToDictionary(entry => entry.Key, entry => entry.Value.Sha256);
                snapshot = _dirty.Order().Select(index =>
                {
                    var current = _cache.GetMappedChunks().Single(chunk => chunk.Index == index);
                    merged[index] = current.Hash;
                    return (index, current.Hash, _cache.ReadChunk(index), _dirtyVersions.GetValueOrDefault(index));
                }).ToArray();
                if (CallbackTrace.PublicationEnabled)
                    CallbackTrace.Publication("snapshot", $"source={(background ? "background" : "foreground")} sequence={sequence} accepted_through={acceptedThrough} versions={string.Join(',', snapshot.Select(item => $"{item.Index}:{item.Version}"))}");
                if (snapshot.Length == 0) return _baseReceipt;
            }

            bool retryAvailable = background;
            async Task PutObjectAsync(ContentObjectKey key, byte[] bytes, bool commit)
            {
                try { Put(key, bytes, commit, ct); }
                catch (CloudPutRejectedException error) when (retryAvailable && error.Message is
                    "Cloud provider I/O failed" or "Provider rejected cloud PUT (code 25)" or "Provider rejected cloud PUT (code 28)")
                {
                    retryAvailable = false;
                    CallbackTrace.Publication("cloud_put_retry", $"commit={commit} key={key.Sha256}");
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    Put(key, bytes, commit, ct);
                }
            }

            var alreadyRemote = _map.Values.Select(key => key.Sha256).ToHashSet(StringComparer.Ordinal);
            foreach (var item in snapshot)
            {
                ct.ThrowIfCancellationRequested();
                bool uploaded = alreadyRemote.Add(item.Hash);
                if (uploaded) await PutObjectAsync(new ContentObjectKey(item.Hash, CloudBlockPipe.ChunkBytes), item.Data, false).ConfigureAwait(false);
                if (CallbackTrace.PublicationEnabled)
                    CallbackTrace.Publication("chunk_upload", $"sequence={sequence} index={item.Index} version={item.Version} hash={item.Hash} disposition={(uploaded ? "ack" : "dedup")}");
            }
            var root = ArenaCloudCheckpoint.BuildManifest(_options, _volume, sequence,
                merged.OrderBy(entry => entry.Key).Select(entry => (entry.Key, entry.Value)).ToArray());
            var receipt = new ContentObjectKey(Convert.ToHexStringLower(SHA256.HashData(root)), root.Length);
            await PutObjectAsync(receipt, root, true).ConfigureAwait(false);
            if (CallbackTrace.PublicationEnabled)
                CallbackTrace.Publication("manifest_published", $"sequence={sequence} accepted_through={acceptedThrough} receipt={receipt.Sha256}/{receipt.Length}");
            PersistBinding(_options, _volume, receipt);
            if (CallbackTrace.PublicationEnabled)
                CallbackTrace.Publication("durable_receipt_ack", $"sequence={sequence} accepted_through={acceptedThrough} receipt={receipt.Sha256}/{receipt.Length}");

            lock (_gate)
            {
                _map = merged.ToDictionary(entry => entry.Key, entry => new ContentObjectKey(entry.Value, CloudBlockPipe.ChunkBytes));
                _baseSequence = sequence;
                _baseReceipt = receipt;
                _publishedWriteSequence = acceptedThrough;
                foreach (var item in snapshot)
                {
                    long currentVersion = _dirtyVersions.GetValueOrDefault(item.Index);
                    bool removed = currentVersion == item.Version && _cache.RemoveChunk(item.Index, item.Hash);
                    if (removed)
                    {
                        _dirty.Remove(item.Index);
                        _dirtyVersions.Remove(item.Index);
                    }
                    if (CallbackTrace.PublicationEnabled)
                        CallbackTrace.Publication("reclaim", $"index={item.Index} version={item.Version} current_version={currentVersion} removed={removed}");
                }
                _syncError = null;
                Monitor.PulseAll(_gate);
            }
            return receipt;
        }
        catch (Exception error)
        {
            if (background && !ct.IsCancellationRequested)
            {
                // Set the failure before releasing _syncGate so it cannot overwrite a newer successful publication.
                lock (_gate)
                {
                    _syncError = error as IOException ?? new IOException("Cloud synchronization failed", error);
                    Monitor.PulseAll(_gate);
                }
            }
            if (CallbackTrace.PublicationEnabled)
                CallbackTrace.Publication("publication_failed", $"error={error.GetType().Name} hresult=0x{error.HResult:X8} cancellation_requested={ct.IsCancellationRequested}");
            throw;
        }
        finally { _syncGate.Release(); }
    }

    private void SignalSync()
    {
        try { _syncSignal.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task SyncLoopAsync()
    {
        var ct = _syncStop.Token;
        try
        {
            while (true)
            {
                await _syncSignal.WaitAsync(ct).ConfigureAwait(false);
                bool highWater;
                lock (_gate) highWater = _dirty.Count >= Math.Max(1, _slots / 2);
                if (!highWater) await Task.Delay(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
                while (_syncSignal.Wait(0)) { }
                try { await SyncNowAsync(ct, background: true).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { /* SyncNow recorded the error; explicit flush can try again. */ }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (CallbackTrace.PublicationEnabled) CallbackTrace.Publication("background_cancel_observed");
        }
    }

    private byte[] GetCleanChunk(long index, ContentObjectKey key)
    {
        int slot = (int)(index % WritableCleanSlots);
        var current = _clean[slot];
        if (current.Index == index && current.Key == key && current.Data is not null) return current.Data;
        var bytes = Fetch(key);
        _clean[slot] = (index, key, bytes);
        return bytes;
    }

    private byte[] Fetch(ContentObjectKey key)
    {
        // Framed requests and their replies share one duplex stream with the sync worker.
        using var transport = CallbackTrace.Measure(CallbackTrace.Phase.Transport);
        lock (_pipeGate)
        {
            if (_pipeFaulted) throw new CloudReadException(CloudReadFailure.Protocol);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(74));
            try { return CloudBlockPipe.FetchAsync(_pipe, key, deadline.Token).GetAwaiter().GetResult(); }
            catch (CloudReadException error)
            {
                if (error.Reason == CloudReadFailure.Protocol || error.InnerException is StoreIntegrityException) _pipeFaulted = true;
                throw;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                _pipeFaulted = true;
                throw new CloudReadException(error is OperationCanceledException ? CloudReadFailure.Timeout : CloudReadFailure.Protocol, error);
            }
        }
    }

    private void Put(ContentObjectKey key, byte[] bytes, bool commit, CancellationToken ct)
    {
        using var transport = CallbackTrace.Measure(CallbackTrace.Phase.Transport);
        lock (_pipeGate)
        {
            if (_pipeFaulted) throw new IOException("Cloud data pipe is unavailable");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            try { CloudBlockPipe.PutAsync(_pipe, key, bytes, commit, deadline.Token).GetAwaiter().GetResult(); }
            catch (Exception error) when (error is OperationCanceledException || error is IOException and not CloudPutRejectedException)
            {
                _pipeFaulted = true;
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_writable)
        {
            if (CallbackTrace.PublicationEnabled)
            {
                lock (_gate) CallbackTrace.Publication("shutdown_dirty", $"accepted_through={_acceptedWriteSequence} versions={string.Join(',', _dirty.Order().Select(index => $"{index}:{_dirtyVersions.GetValueOrDefault(index)}"))}");
            }
            long requested = Stopwatch.GetTimestamp();
            if (CallbackTrace.PublicationEnabled) CallbackTrace.Publication("background_cancel_requested");
            _syncStop.Cancel();
            if (_syncWorker is not null)
            {
                try { await _syncWorker.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                if (CallbackTrace.PublicationEnabled)
                    CallbackTrace.Publication("background_joined", $"wait_ticks={Stopwatch.GetTimestamp() - requested}");
            }
        }
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _cache.DisposeAsync().ConfigureAwait(false);
        _syncGate.Dispose();
        _syncSignal.Dispose();
        _syncStop.Dispose();
    }
}
