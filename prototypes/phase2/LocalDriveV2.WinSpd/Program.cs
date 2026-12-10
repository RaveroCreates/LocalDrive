using System.Globalization;
using System.Text.Json;
using LocalDriveV2.Core;
using Spd;
using Spd.Interop;

if (args is not [var operation, var arenaPath, var volumeId, var logicalText, var budgetText] ||
    operation is not ("create" or "open" or "inspect") || !Path.IsPathFullyQualified(arenaPath) ||
    !Guid.TryParseExact(volumeId, "D", out var id) || id == Guid.Empty ||
    !long.TryParse(logicalText, NumberStyles.None, CultureInfo.InvariantCulture, out var logical) ||
    !long.TryParse(budgetText, NumberStyles.None, CultureInfo.InvariantCulture, out var budget))
{
    Console.Error.WriteLine("Usage: LocalDriveV2.WinSpd create|open|inspect ABSOLUTE_ARENA_DIR VOLUME_GUID LOGICAL_BYTES BUDGET_BYTES");
    return 2;
}

try
{
    const int chunkBytes = 262144;
    var options = new BoundedArenaOptions(arenaPath, budget, logical, chunkBytes);
    await using var store = operation == "create" ? await ArenaChunkStore.CreateAsync(options) : await ArenaChunkStore.OpenAsync(options);
    if (operation == "inspect")
    {
        Console.WriteLine(JsonSerializer.Serialize(new { reservedBytes = store.AllocatedBytes, occupiedChunkBytes = store.GetWriteMetrics().OccupiedBytes }));
        return 0;
    }
    var disk = new ArenaDisk(store, id, logical, chunkBytes);
    using var host = new StorageUnitHost(disk);
    int error = host.Start(null, 0);
    if (error != 0)
    {
        Console.Error.WriteLine($"WinSpd failed to start: Win32 {error} ({new System.ComponentModel.Win32Exception(error).Message}).");
        return 1;
    }
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; host.Shutdown(); };
    Console.WriteLine(JsonSerializer.Serialize(new { volumeId = id, productId = disk.ProductId, logical, budget, allocated = store.AllocatedBytes }));
    host.Wait();
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"WinSpd volume not available: {error.GetBaseException().Message}");
    return 1;
}

internal sealed class ArenaDisk(ArenaChunkStore store, Guid id, long logicalBytes, int chunkBytes) : StorageUnitBase
{
    private const uint BlockBytes = 4096;
    public string ProductId { get; } = "LDV2-" + id.ToString("N")[..10];

    public override void Init(object instance)
    {
        var host = (StorageUnitHost)instance;
        host.Guid = id;
        host.ProductId = ProductId;
        host.ProductRevisionLevel = "0.1";
        host.BlockLength = BlockBytes;
        host.BlockCount = (ulong)logicalBytes / BlockBytes;
        // One 4K sector per callback guarantees no request crosses a COW chunk.
        host.MaxTransferLength = BlockBytes;
        host.CacheSupported = false;
        host.UnmapSupported = false;
    }

    public override void Read(byte[] buffer, ulong lba, uint blocks, bool flush, ref StorageUnitStatus status)
    {
        if (!TryLocate(lba, blocks, buffer.Length, ref status, out long index, out int offset)) return;
        if (flush) store.FlushDurable();
        store.ReadWithinChunk(index, offset, buffer.AsSpan(0, (int)BlockBytes));
    }

    public override void Write(byte[] buffer, ulong lba, uint blocks, bool flush, ref StorageUnitStatus status)
    {
        if (!TryLocate(lba, blocks, buffer.Length, ref status, out long index, out int offset)) return;
        // The engine flushes payload and the WAL commit marker before returning.
        store.WriteWithinChunk(index, offset, buffer.AsSpan(0, (int)BlockBytes));
    }

    public override void Flush(ulong lba, uint blocks, ref StorageUnitStatus status) => store.FlushDurable();

    public override void Unmap(UnmapDescriptor[] descriptors, ref StorageUnitStatus status) => status.SetSense(5, 0x20);

    private bool TryLocate(ulong lba, uint blocks, int bufferLength, ref StorageUnitStatus status, out long index, out int offset)
    {
        index = offset = 0;
        if (lba >= (ulong)logicalBytes / BlockBytes) { status.SetSense(5, 0x21); return false; }
        if (blocks != 1 || bufferLength < BlockBytes) { status.SetSense(5, 0x24); return false; }
        long logicalOffset = checked((long)(lba * BlockBytes));
        index = logicalOffset / chunkBytes;
        offset = (int)(logicalOffset % chunkBytes);
        return true;
    }
}
