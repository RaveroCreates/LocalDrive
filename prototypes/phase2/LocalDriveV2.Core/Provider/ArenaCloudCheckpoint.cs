using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LocalDriveV2.Core.Provider;

// Publishes an unmounted arena. The receipt is a trusted, explicit root; no
// mutable latest pointer, cross-writer merge, or cloud clean-slot eviction.
public static class ArenaCloudCheckpoint
{
    private const int ObjectLimit = 256 * 1024;
    private const int HeaderBytes = 44;
    private const int EntryBytes = 40;
    private const uint Magic = 0x3156444c;

    public static async Task<ContentObjectKey> PublishAsync(BoundedArenaOptions options, Guid volume, IObjectTransport transport, CancellationToken ct)
    {
        CheckOptions(options, volume);
        await using var arena = await ArenaChunkStore.OpenAsync(options, ct);
        var chunks = arena.GetMappedChunks();
        var root = BuildManifest(options, volume, arena.Sequence, chunks);
        var uploaded = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < chunks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (index, hash) = chunks[i];
            if (uploaded.Add(hash))
            {
                var data = arena.ReadChunk(index);
                await transport.PutAsync(new(hash, data.Length), data, ct);
            }
        }
        var receipt = new ContentObjectKey(Convert.ToHexStringLower(SHA256.HashData(root)), root.Length);
        await transport.PutAsync(receipt, root, ct);
        return receipt;
    }

    public static async Task RestoreAsync(BoundedArenaOptions options, Guid volume, ContentObjectKey receipt, IObjectTransport transport, CancellationToken ct)
    {
        CheckOptions(options, volume);
        receipt.Validate(ObjectLimit);
        if (Directory.Exists(options.DirectoryPath) || File.Exists(options.DirectoryPath)) throw new IOException("Cloud restore requires a fresh directory");
        var root = await ReadCheckedAsync(transport, receipt, ct);
        var entries = Parse(root.Span, options, volume);
        var layout = BoundedArena.ComputeLayout(options);
        if (entries.Length >= layout.SlotCount) throw new StoreCapacityException("The restored mapping plus a COW slot will not fit in this arena");
        var target = Path.GetFullPath(options.DirectoryPath);
        string staging = target + ".restore-" + Guid.NewGuid().ToString("N");
        await using (var arena = await ArenaChunkStore.CreateAsync(options with { DirectoryPath = staging }, ct))
        {
            foreach (var (index, key) in entries)
            {
                var data = await ReadCheckedAsync(transport, key, ct);
                arena.WriteChunk(index, data.Span);
            }
            arena.Checkpoint();
        }
        ct.ThrowIfCancellationRequested();
        Directory.Move(staging, target);
    }

    internal static byte[] BuildManifest(BoundedArenaOptions options, Guid volume, long sequence, (long Index, string Hash)[] chunks)
    {
        if (chunks.Length > (ObjectLimit - HeaderBytes) / EntryBytes) throw new StoreCapacityException("Cloud checkpoint exceeds the single-root manifest limit");
        var root = new byte[HeaderBytes + EntryBytes * chunks.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(root, Magic);
        volume.TryWriteBytes(root.AsSpan(4, 16));
        BinaryPrimitives.WriteInt64LittleEndian(root.AsSpan(20), options.LogicalCapacityBytes);
        BinaryPrimitives.WriteInt32LittleEndian(root.AsSpan(28), options.ChunkBytes);
        BinaryPrimitives.WriteInt64LittleEndian(root.AsSpan(32), sequence);
        BinaryPrimitives.WriteInt32LittleEndian(root.AsSpan(40), chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            var offset = HeaderBytes + i * EntryBytes;
            BinaryPrimitives.WriteInt64LittleEndian(root.AsSpan(offset), chunks[i].Index);
            Convert.FromHexString(chunks[i].Hash).CopyTo(root, offset + 8);
        }
        return root;
    }

    private static void CheckOptions(BoundedArenaOptions options, Guid volume)
    {
        options.Validate();
        if (volume == Guid.Empty || options.ChunkBytes != ObjectLimit || options.LogicalCapacityBytes % options.ChunkBytes != 0)
            throw new ArgumentException("Cloud checkpoints require a volume GUID and the existing 256 KiB block-engine geometry");
    }

    public static (long Index, ContentObjectKey Key)[] ParseVerifiedMapping(ReadOnlySpan<byte> data, BoundedArenaOptions options, Guid volume, ContentObjectKey receipt)
    {
        CheckOptions(options, volume);
        receipt.Validate(ObjectLimit);
        if (data.Length != receipt.Length || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), receipt.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new StoreIntegrityException("Cloud checkpoint SHA-256 did not verify");
        return Parse(data, options, volume);
    }

    private static (long Index, ContentObjectKey Key)[] Parse(ReadOnlySpan<byte> data, BoundedArenaOptions options, Guid volume)
    {
        if (data.Length < HeaderBytes || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic || new Guid(data.Slice(4, 16)) != volume ||
            BinaryPrimitives.ReadInt64LittleEndian(data[20..]) != options.LogicalCapacityBytes ||
            BinaryPrimitives.ReadInt32LittleEndian(data[28..]) != options.ChunkBytes || BinaryPrimitives.ReadInt64LittleEndian(data[32..]) < 0)
            throw new StoreIntegrityException("Cloud checkpoint does not match this volume or geometry");
        int count = BinaryPrimitives.ReadInt32LittleEndian(data[40..]);
        if (count < 0 || count > (ObjectLimit - HeaderBytes) / EntryBytes || data.Length != HeaderBytes + count * EntryBytes)
            throw new StoreIntegrityException("Invalid cloud checkpoint length");
        var entries = new (long, ContentObjectKey)[count];
        long last = -1;
        for (int i = 0; i < count; i++)
        {
            var item = data.Slice(HeaderBytes + i * EntryBytes, EntryBytes);
            long index = BinaryPrimitives.ReadInt64LittleEndian(item);
            if (index <= last || index >= options.LogicalCapacityBytes / options.ChunkBytes) throw new StoreIntegrityException("Invalid cloud chunk address");
            entries[i] = (index, new(Convert.ToHexStringLower(item[8..]), options.ChunkBytes));
            last = index;
        }
        return entries;
    }

    private static async Task<ReadOnlyMemory<byte>> ReadCheckedAsync(IObjectTransport transport, ContentObjectKey key, CancellationToken ct)
    {
        var bytes = await transport.ReadRangeAsync(key, 0, checked((int)key.Length), ct);
        if (bytes.Length != key.Length || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), key.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new StoreIntegrityException("Cloud object length or SHA-256 did not verify");
        return bytes;
    }
}
