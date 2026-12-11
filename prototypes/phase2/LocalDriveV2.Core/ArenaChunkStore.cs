using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace LocalDriveV2.Core;

// One sparse block stream backed by fixed, checksummed copy-on-write chunks.
public sealed class ArenaChunkStore : IAsyncDisposable
{
    private const int HashBytes = 32;
    private const int EntryBytes = 16 + HashBytes;
    private const int RecordBodyBytes = 8 + EntryBytes;
    private const int RecordBytes = RecordBodyBytes + HashBytes + 8;
    private const int RecordStride = 4096;
    private const int SuperBodyBytes = 24 + HashBytes;
    private const int SuperBytes = SuperBodyBytes + HashBytes;
    private const int MaxEntries = (BoundedArena.CheckpointBankBytes - 12) / EntryBytes;
    private const long Committed = 0x5244413247444C43L;
    private static readonly byte[] EmptyEpoch = new byte[BoundedArena.WalEpochBytes];
    private readonly BoundedArena _arena;
    private readonly object _gate = new();
    private readonly Dictionary<long, (long Slot, byte[] Hash)> _map = new();
    private readonly HashSet<long> _slots = new();
    private long _sequence;
    private long _generation;
    private int _walNext;
    private bool _faulted;
    private bool _disposed;
    private long _dataTicks, _journalTicks, _checkpointTicks, _copyTicks, _flushTicks, _writes;

    public (long Writes, long OccupiedBytes, TimeSpan Copy, TimeSpan DataIo, TimeSpan Journal, TimeSpan Checkpoint, TimeSpan ExplicitFlush) GetWriteMetrics()
    {
        lock (_gate)
        {
            EnsureUsable();
            return (_writes, checked((long)_slots.Count * _arena.Layout.ChunkBytes), Stopwatch.GetElapsedTime(0, _copyTicks),
                Stopwatch.GetElapsedTime(0, _dataTicks), Stopwatch.GetElapsedTime(0, _journalTicks),
                Stopwatch.GetElapsedTime(0, _checkpointTicks), Stopwatch.GetElapsedTime(0, _flushTicks));
        }
    }

    public (long Occupied, long? Dirty, long? FreeDirty)? TryCallbackOccupancy()
    {
        if (!Monitor.TryEnter(_gate)) return null;
        try { return ((long)_slots.Count * _arena.Layout.ChunkBytes, null, null); }
        finally { Monitor.Exit(_gate); }
    }

    private ArenaChunkStore(BoundedArena arena) => _arena = arena;

    internal Action? OnWalBodyFlushed { get; set; }
    internal Action? OnFirstSuperblockFlushed { get; set; }

    public static async Task<ArenaChunkStore> CreateAsync(BoundedArenaOptions options, CancellationToken cancellationToken = default)
    {
        ValidateLayout(options);
        var store = new ArenaChunkStore(await BoundedArena.CreateAsync(options, cancellationToken).ConfigureAwait(false));
        try { store.Checkpoint(); return store; }
        catch { await store.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public static async Task<ArenaChunkStore> OpenAsync(BoundedArenaOptions options, CancellationToken cancellationToken = default)
    {
        ValidateLayout(options);
        var store = new ArenaChunkStore(await BoundedArena.OpenAsync(options, cancellationToken).ConfigureAwait(false));
        try { store.Recover(); return store; }
        catch { await store.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public long Sequence { get { lock (_gate) { EnsureUsable(); return _sequence; } } }
    public long AllocatedBytes { get { lock (_gate) { EnsureUsable(); return _arena.RequeryAllocation().AllocatedBytes; } } }

    internal (long Index, string Hash)[] GetMappedChunks()
    {
        lock (_gate)
        {
            EnsureUsable();
            return _map.OrderBy(entry => entry.Key).Select(entry => (entry.Key, Convert.ToHexStringLower(entry.Value.Hash))).ToArray();
        }
    }

    public byte[] ReadChunk(long index)
    {
        lock (_gate)
        {
            EnsureUsable();
            ValidateIndex(index);
            var data = new byte[_arena.Layout.ChunkBytes];
            if (!_map.TryGetValue(index, out var entry)) return data;
            using (CallbackTrace.Measure(CallbackTrace.Phase.Local))
                _arena.ReadReserved(SlotOffset(entry.Slot), data);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(data), entry.Hash))
                throw new StoreIntegrityException("Referenced arena slot failed its checksum");
            return data;
        }
    }

    public long WriteChunk(long index, ReadOnlySpan<byte> data) => WriteChunk(index, data, null);

    private long WriteChunk(long index, ReadOnlySpan<byte> data, byte[]? engineOwned)
    {
        lock (_gate)
        {
            EnsureUsable();
            ValidateIndex(index);
            if (data.Length != _arena.Layout.ChunkBytes) throw new ArgumentException("A full chunk is required", nameof(data));
            var exists = _map.ContainsKey(index);
            if (!exists && (_map.Count >= MaxEntries || _slots.Count >= _arena.Layout.SlotCount - 1))
                throw new StoreCapacityException("No free logical entries; one slot is reserved for copy-on-write");
            var slot = 0L;
            while (_slots.Contains(slot)) slot++;
            var sequence = checked(_sequence + 1);
            var copyStart = Stopwatch.GetTimestamp();
            var owned = engineOwned ?? data.ToArray();
            _copyTicks += Stopwatch.GetTimestamp() - copyStart;
            var hash = SHA256.HashData(owned);
            Span<byte> record = stackalloc byte[RecordBytes];
            PutLong(record, sequence);
            WriteEntry(record[8..], index, slot, hash);
            SHA256.HashData(record[..RecordBodyBytes], record.Slice(RecordBodyBytes, HashBytes));
            PutLong(record[^8..], Committed);
            try
            {
                if (_walNext > BoundedArena.WalEpochBytes - RecordStride) PublishCheckpoint();
                var offset = WalOffset(_generation) + _walNext;
                var dataStart = Stopwatch.GetTimestamp();
                using (CallbackTrace.Measure(CallbackTrace.Phase.Local))
                {
                    _arena.WriteReserved(SlotOffset(slot), owned);
                    _arena.Flush();
                }
                _dataTicks += Stopwatch.GetTimestamp() - dataStart;
                var journalStart = Stopwatch.GetTimestamp();
                WriteWalRecord(offset, record);
                _journalTicks += Stopwatch.GetTimestamp() - journalStart;
                _writes++;
                ApplyEntry(index, slot, hash);
                _walNext += RecordStride;
                _sequence = sequence;
                return sequence;
            }
            catch { _faulted = true; throw; }
        }
    }

    public bool RemoveChunk(long index, string expectedHash)
    {
        lock (_gate)
        {
            EnsureUsable();
            ValidateIndex(index);
            if (!_map.TryGetValue(index, out var current)) return false;
            byte[] expected;
            try { expected = Convert.FromHexString(expectedHash); }
            catch (FormatException) { throw new ArgumentException("Expected SHA-256 is invalid", nameof(expectedHash)); }
            if (expected.Length != HashBytes || !CryptographicOperations.FixedTimeEquals(current.Hash, expected)) return false;
            var sequence = checked(_sequence + 1);
            Span<byte> record = stackalloc byte[RecordBytes];
            PutLong(record, sequence);
            WriteEntry(record[8..], index, -1, new byte[HashBytes]);
            SHA256.HashData(record[..RecordBodyBytes], record.Slice(RecordBodyBytes, HashBytes));
            PutLong(record[^8..], Committed);
            try
            {
                if (_walNext > BoundedArena.WalEpochBytes - RecordStride) PublishCheckpoint();
                var offset = WalOffset(_generation) + _walNext;
                WriteWalRecord(offset, record);
                _slots.Remove(current.Slot);
                _map.Remove(index);
                _walNext += RecordStride;
                _sequence = sequence;
                return true;
            }
            catch { _faulted = true; throw; }
        }
    }

    private void WriteWalRecord(long offset, ReadOnlySpan<byte> record)
    {
        using var journal = CallbackTrace.Measure(CallbackTrace.Phase.Journal);
        _arena.WriteReserved(offset, record[..^8]);
        _arena.Flush();
        OnWalBodyFlushed?.Invoke();
        _arena.WriteReserved(offset + RecordBytes - 8, record[^8..]);
        _arena.Flush();
    }

    public void ReadWithinChunk(long index, int offset, Span<byte> destination)
    {
        ValidateChunkRange(offset, destination.Length);
        ReadChunk(index).AsSpan(offset, destination.Length).CopyTo(destination);
    }

    public long WriteWithinChunk(long index, int offset, ReadOnlySpan<byte> source)
    {
        ValidateChunkRange(offset, source.Length);
        lock (_gate)
        {
            var data = ReadChunk(index);
            var copyStart = Stopwatch.GetTimestamp();
            source.CopyTo(data.AsSpan(offset));
            _copyTicks += Stopwatch.GetTimestamp() - copyStart;
            return WriteChunk(index, data, data);
        }
    }

    public void FlushDurable()
    {
        lock (_gate)
        {
            EnsureUsable();
            var start = Stopwatch.GetTimestamp();
            using var local = CallbackTrace.Measure(CallbackTrace.Phase.Local);
            try { _arena.Flush(); }
            catch { _faulted = true; throw; }
            finally { _flushTicks += Stopwatch.GetTimestamp() - start; }
        }
    }

    private void ValidateChunkRange(int offset, int length)
    {
        if (offset < 0 || length <= 0 || offset > _arena.Layout.ChunkBytes - length)
            throw new ArgumentOutOfRangeException(nameof(offset), "A single block request cannot cross a chunk boundary");
    }

    public void Checkpoint()
    {
        lock (_gate)
        {
            EnsureUsable();
            try { PublishCheckpoint(); }
            catch { _faulted = true; throw; }
        }
    }

    private void PublishCheckpoint()
    {
        using var journal = CallbackTrace.Measure(CallbackTrace.Phase.Journal);
        var start = Stopwatch.GetTimestamp();
        var generation = checked(_generation + 1);
        var checkpoint = new byte[12 + _map.Count * EntryBytes];
        PutLong(checkpoint, _sequence);
        BinaryPrimitives.WriteInt32LittleEndian(checkpoint.AsSpan(8), _map.Count);
        var cursor = 12;
        foreach (var (index, entry) in _map)
        {
            WriteEntry(checkpoint.AsSpan(cursor), index, entry.Slot, entry.Hash);
            cursor += EntryBytes;
        }
        _arena.WriteReserved(BankOffset(generation), checkpoint);
        _arena.Flush();
        _arena.WriteReserved(WalOffset(generation), EmptyEpoch);
        _arena.Flush();

        var superblock = new byte[SuperBytes];
        PutLong(superblock, Committed);
        PutLong(superblock.AsSpan(8), generation);
        PutLong(superblock.AsSpan(16), checkpoint.Length);
        SHA256.HashData(checkpoint, superblock.AsSpan(24, HashBytes));
        SHA256.HashData(superblock.AsSpan(0, SuperBodyBytes), superblock.AsSpan(SuperBodyBytes));
        PublishBoth(superblock);
        _generation = generation;
        _walNext = 0;
        _checkpointTicks += Stopwatch.GetTimestamp() - start;
    }

    private void PublishBoth(ReadOnlySpan<byte> superblock)
    {
        _arena.WriteReserved(SuperOffset(0), superblock);
        _arena.Flush();
        OnFirstSuperblockFlushed?.Invoke();
        _arena.WriteReserved(SuperOffset(1), superblock);
        _arena.Flush();
    }

    private void Recover()
    {
        var first = ReadSuper(0);
        var second = ReadSuper(1);
        if (first is null && second is null) throw new StoreIntegrityException("No valid arena superblock");
        if (first is not null && second is not null && Long(first.AsSpan(8)) == Long(second.AsSpan(8)) && !first.AsSpan().SequenceEqual(second))
            throw new StoreIntegrityException("Conflicting arena superblocks");
        var chosen = second is null || first is not null && Long(first.AsSpan(8)) >= Long(second.AsSpan(8)) ? first! : second;
        _generation = Long(chosen.AsSpan(8));
        var checkpointLength = Long(chosen.AsSpan(16));
        if (checkpointLength is < 12 or > BoundedArena.CheckpointBankBytes) throw new StoreIntegrityException("Invalid checkpoint length");
        var checkpoint = new byte[(int)checkpointLength];
        _arena.ReadReserved(BankOffset(_generation), checkpoint);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(checkpoint), chosen.AsSpan(24, HashBytes)))
            throw new StoreIntegrityException("Checkpoint checksum mismatch");
        _sequence = Long(checkpoint);
        var count = BinaryPrimitives.ReadInt32LittleEndian(checkpoint.AsSpan(8));
        if (_sequence < 0 || count < 0 || count > MaxEntries || count >= _arena.Layout.SlotCount || checkpoint.Length != 12 + count * EntryBytes)
            throw new StoreIntegrityException("Invalid checkpoint entry count or sequence");
        for (var i = 0; i < count; i++) RecoverEntry(checkpoint.AsSpan(12 + i * EntryBytes), checkpoint: true);

        var epoch = new byte[BoundedArena.WalEpochBytes];
        _arena.ReadReserved(WalOffset(_generation), epoch);
        while (_walNext <= BoundedArena.WalEpochBytes - RecordStride)
        {
            var record = epoch.AsSpan(_walNext, RecordBytes);
            var marker = Long(record[^8..]);
            if (marker == 0)
            {
                if (epoch.AsSpan(_walNext + RecordStride).ContainsAnyExcept((byte)0))
                    throw new StoreIntegrityException("Arena WAL has data after an uncommitted frame");
                break;
            }
            if (marker != Committed || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(record[..RecordBodyBytes]), record.Slice(RecordBodyBytes, HashBytes)) || Long(record) != checked(_sequence + 1))
                throw new StoreIntegrityException("Invalid committed arena WAL record");
            RecoverEntry(record[8..], checkpoint: false);
            _sequence++;
            _walNext += RecordStride;
        }

        // Repair redundancy without writing over the only valid copy first.
        if (first is null || !first.AsSpan().SequenceEqual(chosen)) { _arena.WriteReserved(SuperOffset(0), chosen); _arena.Flush(); }
        if (second is null || !second.AsSpan().SequenceEqual(chosen)) { _arena.WriteReserved(SuperOffset(1), chosen); _arena.Flush(); }
    }

    private byte[]? ReadSuper(int copy)
    {
        var bytes = new byte[SuperBytes];
        _arena.ReadReserved(SuperOffset(copy), bytes);
        return Long(bytes) == Committed && Long(bytes.AsSpan(8)) > 0 &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes.AsSpan(0, SuperBodyBytes)), bytes.AsSpan(SuperBodyBytes)) ? bytes : null;
    }

    private void RecoverEntry(ReadOnlySpan<byte> bytes, bool checkpoint)
    {
        var index = Long(bytes);
        var slot = Long(bytes[8..]);
        if (!ValidIndex(index)) throw new StoreIntegrityException("Invalid arena logical address");
        if (slot == -1)
        {
            if (checkpoint || bytes.Slice(16, HashBytes).ContainsAnyExcept((byte)0) || !_map.TryGetValue(index, out var old))
                throw new StoreIntegrityException("Invalid arena removal record");
            _map.Remove(index);
            _slots.Remove(old.Slot);
            return;
        }
        if (slot < 0 || slot >= _arena.Layout.SlotCount || _slots.Contains(slot) ||
            (checkpoint && _map.ContainsKey(index)) || (!_map.ContainsKey(index) && (_map.Count >= MaxEntries || _slots.Count >= _arena.Layout.SlotCount - 1)))
            throw new StoreIntegrityException("Invalid arena slot reference");
        ApplyEntry(index, slot, bytes.Slice(16, HashBytes).ToArray());
    }

    private void ApplyEntry(long index, long slot, byte[] hash)
    {
        if (_map.TryGetValue(index, out var old)) _slots.Remove(old.Slot);
        _map[index] = (slot, hash);
        _slots.Add(slot);
    }

    private static void ValidateLayout(BoundedArenaOptions options)
    {
        if (BoundedArena.ComputeLayout(options).SlotCount < 2 || options.LogicalCapacityBytes % options.ChunkBytes != 0)
            throw new ArgumentException("Arena store requires two slots and a chunk-aligned logical capacity", nameof(options));
    }

    private bool ValidIndex(long index) => index >= 0 && index < _arena.Layout.LogicalCapacityBytes / _arena.Layout.ChunkBytes;
    private void ValidateIndex(long index) { if (!ValidIndex(index)) throw new ArgumentOutOfRangeException(nameof(index)); }
    private long SlotOffset(long slot) => checked(_arena.Layout.FixedBytes + slot * _arena.Layout.ChunkBytes);
    private static long SuperOffset(int copy) => BoundedArena.HeaderBytes + copy * BoundedArena.SuperblockBytes;
    private static long WalOffset(long generation) => SuperOffset(2) + (generation % 2) * BoundedArena.WalEpochBytes;
    private static long BankOffset(long generation) => SuperOffset(2) + 2L * BoundedArena.WalEpochBytes + (generation % 2) * BoundedArena.CheckpointBankBytes;
    private static long Long(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadInt64LittleEndian(source);
    private static void PutLong(Span<byte> target, long value) => BinaryPrimitives.WriteInt64LittleEndian(target, value);

    private static void WriteEntry(Span<byte> target, long index, long slot, ReadOnlySpan<byte> hash)
    {
        PutLong(target, index);
        PutLong(target[8..], slot);
        hash.CopyTo(target[16..]);
    }

    private void EnsureUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted) throw new StoreIntegrityException("Arena is faulted; reopen for recovery");
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            return _arena.DisposeAsync();
        }
    }
}
