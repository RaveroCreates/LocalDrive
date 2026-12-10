namespace LocalDriveV2.Core;

public sealed class ChunkStore : IAsyncDisposable
{
    private readonly StoreOptions _options; private readonly FileStream _journal; private readonly FileStream _writer; private readonly SemaphoreSlim _gate = new(1, 1); private readonly object _state = new();
    private readonly Dictionary<Guid, SortedDictionary<long, byte[]>> _chunks = new(); private readonly Dictionary<Guid, long> _lengths = new(); private readonly Dictionary<string, byte[]> _metadata = new(StringComparer.Ordinal);
    private ulong _sequence; private bool _disposed; private bool _faulted;
    private ChunkStore(StoreOptions options, FileStream writer, FileStream journal) { _options = options; _writer = writer; _journal = journal; Replay(); }

    public static Task<ChunkStore> OpenAsync(StoreOptions options, IObjectTransport? transport = null, CancellationToken ct = default)
    {
        options.Validate(); ct.ThrowIfCancellationRequested(); var root = Path.GetFullPath(options.Path); Directory.CreateDirectory(root); FileStream? writer = null; FileStream? journal = null;
        try
        {
            try { writer = new FileStream(Path.Combine(root, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); } catch (IOException ex) { throw new WriterConflictException($"Store is already open: {ex.Message}"); }
            var configPath = Path.Combine(root, "store.config"); var config = $"{options.ChunkBytes}\n{options.LogicalCapacityBytes}\n{options.CacheBudgetBytes}\n";
            if (File.Exists(configPath) && File.ReadAllText(configPath) != config) throw new StoreIntegrityException("Store layout options changed");
            if (!File.Exists(configPath)) File.WriteAllText(configPath, config);
            journal = new FileStream(Path.Combine(root, "journal.bin"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough); journal.Seek(0, SeekOrigin.End);
            var store = new ChunkStore(options, writer, journal); writer = null; journal = null; return Task.FromResult(store);
        }
        catch { journal?.Dispose(); writer?.Dispose(); throw; }
    }

    public long GetLength(Guid streamId) { lock (_state) return _lengths.GetValueOrDefault(streamId); }
    public byte[]? ReadMetadata(string key) { lock (_state) return _metadata.TryGetValue(key, out var value) ? value.ToArray() : null; }
    public IEnumerable<KeyValuePair<string, byte[]>> EnumerateMetadata(string prefix) { lock (_state) return _metadata.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(x => new KeyValuePair<string, byte[]>(x.Key, x.Value.ToArray())).ToArray(); }
    public ValueTask<int> ReadAsync(Guid streamId, long offset, Memory<byte> target, CancellationToken ct = default)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset)); ct.ThrowIfCancellationRequested(); lock (_state) { EnsureUsable(); var length = _lengths.GetValueOrDefault(streamId); if (offset >= length) return ValueTask.FromResult(0); var count = (int)Math.Min(target.Length, length - offset); target.Span[..count].Clear(); if (_chunks.TryGetValue(streamId, out var chunks)) foreach (var pair in chunks) { var start = pair.Key; var end = start + pair.Value.Length; var copyStart = Math.Max(start, offset); var copyEnd = Math.Min(end, offset + count); if (copyEnd > copyStart) pair.Value.AsSpan((int)(copyStart - start), (int)(copyEnd - copyStart)).CopyTo(target.Span[(int)(copyStart - offset)..]); } return ValueTask.FromResult(count); }
    }

    public async Task<ulong> CommitAsync(StoreTransaction transaction, CancellationToken ct = default)
    {
        var mutations = transaction.Mutations;
        ct.ThrowIfCancellationRequested();
        Validate(mutations);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureUsable();
            if (mutations.Count == 0) return _sequence;
            var sequence = checked(_sequence + 1);
            var record = Journal.Encode(sequence, mutations);
            if (_journal.Length + record.Length + new FileInfo(Path.Combine(_options.Path, "store.config")).Length > _options.CacheBudgetBytes)
                throw new StoreCapacityException("Cache budget exhausted");

            try
            {
                _journal.Seek(0, SeekOrigin.End);
                await _journal.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
                _journal.Flush(true);
                lock (_state) { Apply(mutations); _sequence = sequence; }
                return sequence;
            }
            catch { lock (_state) _faulted = true; throw; }
        }
        finally { _gate.Release(); }
    }
    private void Validate(IReadOnlyList<object> mutations)
    {
        if (mutations.Count > Journal.MaxMutations) throw new StoreCapacityException("Transaction mutation count exceeds limit");
        foreach (var m in mutations) switch (m) { case WriteExtent x when x.Offset < 0 || x.Data.Length == 0 || x.Offset > _options.LogicalCapacityBytes - x.Data.Length: throw new ArgumentOutOfRangeException(nameof(mutations)); case ResizeStream x when x.Length < 0 || x.Length > _options.LogicalCapacityBytes: throw new ArgumentOutOfRangeException(nameof(mutations)); case DiscardExtent x when x.Offset < 0 || x.Length < 0 || x.Offset > _options.LogicalCapacityBytes - x.Length: throw new ArgumentOutOfRangeException(nameof(mutations)); case PutMetadata x when x.Key.Length == 0 || x.Key.Length > 256 || x.Value.Length > 65536: throw new ArgumentOutOfRangeException(nameof(mutations)); }
    }
    private void Apply(IEnumerable<object> mutations) { foreach (var m in mutations) switch (m) { case WriteExtent x: Write(x); break; case ResizeStream x: if (x.Length < GetLength(x.StreamId) && _chunks.TryGetValue(x.StreamId, out var map)) ReplaceRange(map, x.Length, GetLength(x.StreamId) - x.Length, null); _lengths[x.StreamId] = x.Length; break; case DiscardExtent x: Discard(x); break; case PutMetadata x: _metadata[x.Key] = x.Value.ToArray(); break; case DeleteMetadata x: _metadata.Remove(x.Key); break; } }
    private void Write(WriteExtent x) { if (!_chunks.TryGetValue(x.StreamId, out var map)) _chunks[x.StreamId] = map = new(); ReplaceRange(map, x.Offset, x.Data.Length, x.Data); _lengths[x.StreamId] = Math.Max(GetLength(x.StreamId), x.Offset + x.Data.Length); }
    private void Discard(DiscardExtent x) { if (_chunks.TryGetValue(x.StreamId, out var map)) ReplaceRange(map, x.Offset, x.Length, null); }
    private static void ReplaceRange(SortedDictionary<long, byte[]> map, long offset, long length, byte[]? replacement) { var end = checked(offset + length); var keep = new List<(long Offset, byte[] Data)>(); foreach (var pair in map.Where(p => p.Key < end && p.Key + p.Value.Length > offset).ToArray()) { map.Remove(pair.Key); var oldEnd = pair.Key + pair.Value.Length; if (pair.Key < offset) keep.Add((pair.Key, pair.Value[..(int)(offset - pair.Key)])); if (oldEnd > end) keep.Add((end, pair.Value[(int)(end - pair.Key)..])); } foreach (var item in keep) map[item.Offset] = item.Data; if (replacement is not null && replacement.Length != 0) map[offset] = replacement.ToArray(); }
    private void Replay() { _journal.Seek(0, SeekOrigin.Begin); ulong expected = 1; foreach (var record in Journal.Read(_journal)) { if (record.Sequence != expected) throw new StoreIntegrityException("Journal sequence discontinuity"); lock (_state) Apply(record.Mutations); _sequence = expected++; } _journal.Seek(0, SeekOrigin.End); }
    public StoreMetrics GetMetrics() { lock (_state) { EnsureUsable(); return new(_journal.Length + new FileInfo(Path.Combine(_options.Path, "store.config")).Length, _sequence, _lengths.Count, _metadata.Count); } }
    public async Task<ulong> FlushLocalAsync(CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); await _gate.WaitAsync(ct).ConfigureAwait(false); try { EnsureUsable(); _journal.Flush(true); return _sequence; } catch { _faulted = true; throw; } finally { _gate.Release(); } }
    private void EnsureUsable() { if (_disposed) throw new ObjectDisposedException(nameof(ChunkStore)); if (_faulted) throw new StoreIntegrityException("Store is faulted; reopen for recovery"); }
    public ValueTask DisposeAsync() { if (!_disposed) { _gate.Wait(); try { _disposed = true; _journal.Dispose(); _writer.Dispose(); } finally { _gate.Release(); _gate.Dispose(); } } return ValueTask.CompletedTask; }
}
