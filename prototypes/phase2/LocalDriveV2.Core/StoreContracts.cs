namespace LocalDriveV2.Core;

public sealed record StoreOptions(string Path, long CacheBudgetBytes, long LogicalCapacityBytes, int ChunkBytes)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Path) || CacheBudgetBytes <= 0 || LogicalCapacityBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(Path));
        if (ChunkBytes is not (262144 or 1048576 or 4194304 or 16777216))
            throw new ArgumentOutOfRangeException(nameof(ChunkBytes));
        if (CacheBudgetBytes < 4096) throw new ArgumentOutOfRangeException(nameof(CacheBudgetBytes));
    }
}

public sealed record WriteExtent(Guid StreamId, long Offset, byte[] Data);
public sealed record ResizeStream(Guid StreamId, long Length);
public sealed record DiscardExtent(Guid StreamId, long Offset, long Length);
public sealed record PutMetadata(string Key, byte[] Value);
public sealed record DeleteMetadata(string Key);
public sealed class StoreTransaction
{
    public IReadOnlyList<object> Mutations { get; }
    public StoreTransaction(IEnumerable<object> mutations) => Mutations = mutations.Select(Clone).ToArray();

    private static object Clone(object mutation) => mutation switch
    {
        WriteExtent x => new WriteExtent(x.StreamId, x.Offset, x.Data.ToArray()),
        ResizeStream x => x with { },
        DiscardExtent x => x with { },
        PutMetadata x => new PutMetadata(x.Key, x.Value.ToArray()),
        DeleteMetadata x => x with { },
        _ => throw new ArgumentException("Unknown mutation", nameof(mutation))
    };
}

public sealed class StoreCapacityException(string message) : IOException(message);
public sealed class StoreIntegrityException(string message) : IOException(message);
public sealed class WriterConflictException(string message) : IOException(message);

public sealed record ContentObjectKey(string Sha256, long Length)
{
    public void Validate(int maximumBytes)
    {
        if (Sha256.Length != 64 || Sha256.Any(c => !Uri.IsHexDigit(c)) || Length <= 0 || Length > maximumBytes)
            throw new ArgumentOutOfRangeException(nameof(ContentObjectKey));
    }
}

public sealed record ObjectOwnership(string RunId, string VolumeId, string ObjectName)
{
    public void Validate()
    {
        static bool Safe(string value) => value.Length is > 0 and <= 128 && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
        if (!Safe(RunId) || !Safe(VolumeId) || !Safe(ObjectName)) throw new ArgumentException("Invalid generated ownership namespace");
    }
}

public interface IObjectTransport
{
    Task<ReadOnlyMemory<byte>> ReadRangeAsync(ContentObjectKey key, long offset, int length, CancellationToken ct = default);
    Task PutAsync(ContentObjectKey key, ReadOnlyMemory<byte> content, CancellationToken ct = default);
    Task DeleteUnreferencedAsync(ContentObjectKey key, ObjectOwnership ownership, CancellationToken ct = default);
}
public sealed record StoreMetrics(long LogicalStorageBytes, ulong Sequence, int StreamCount, int MetadataCount);
