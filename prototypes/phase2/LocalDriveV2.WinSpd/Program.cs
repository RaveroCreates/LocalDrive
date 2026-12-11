using System.Globalization;
using System.Text.Json;
using LocalDriveV2.Core;
using LocalDriveV2.Core.Provider;
using Spd;
using Spd.Interop;

bool cloudRead = args is ["cloud-read" or "cloud-write" or "cloud-resume" or "cloud-publish", _, _, _, _, _, _, _, _];
bool writable = cloudRead && args[0] != "cloud-read";
string? pipeName = cloudRead ? args[5] : null;
uint serverPid = 0;
ContentObjectKey? receipt = cloudRead && uint.TryParse(args[8], NumberStyles.None, CultureInfo.InvariantCulture, out serverPid) && serverPid != 0 && int.TryParse(args[7], NumberStyles.None, CultureInfo.InvariantCulture, out int rootLength)
    ? new ContentObjectKey(args[6], rootLength) : null;
if ((cloudRead ? args[..5] : args) is not [var operation, var arenaPath, var volumeId, var logicalText, var budgetText] ||
    (operation is not ("create" or "open" or "inspect") && (!cloudRead || receipt is null || !Guid.TryParseExact(pipeName, "N", out _))) || !Path.IsPathFullyQualified(arenaPath) ||
    !Guid.TryParseExact(volumeId, "D", out var id) || id == Guid.Empty ||
    !long.TryParse(logicalText, NumberStyles.None, CultureInfo.InvariantCulture, out var logical) ||
    !long.TryParse(budgetText, NumberStyles.None, CultureInfo.InvariantCulture, out var budget))
{
    Console.Error.WriteLine("Usage: LocalDriveV2.WinSpd create|open|inspect ABSOLUTE_ARENA_DIR VOLUME_GUID LOGICAL_BYTES BUDGET_BYTES");
    Console.Error.WriteLine("       LocalDriveV2.WinSpd cloud-read|cloud-write|cloud-resume|cloud-publish CACHE_DIR VOLUME_GUID LOGICAL_BYTES BUDGET_BYTES PIPE_GUID ROOT_SHA256 ROOT_LENGTH SIGNIN_PID");
    return 2;
}

try
{
    const int chunkBytes = 262144;
    var options = new BoundedArenaOptions(arenaPath, budget, logical, chunkBytes);
    await using var cloud = cloudRead ? await CloudBlockReader.OpenFreshAsync(pipeName!, serverPid, options, id, receipt!, writable, operation is "cloud-resume" or "cloud-publish") : null;
    await using var store = cloudRead ? null : operation == "create" ? await ArenaChunkStore.CreateAsync(options) : await ArenaChunkStore.OpenAsync(options);
    if (operation == "cloud-publish")
    {
        Console.WriteLine(JsonSerializer.Serialize(new { published = cloud!.Publish() }));
        return 0;
    }
    if (operation == "inspect")
    {
        Console.WriteLine(JsonSerializer.Serialize(new { reservedBytes = store!.AllocatedBytes, occupiedChunkBytes = store.GetWriteMetrics().OccupiedBytes }));
        return 0;
    }
    var disk = new ArenaDisk(store, cloud, id, logical, chunkBytes);
    using var host = new StorageUnitHost(disk);
    int error = host.Start(null, 0);
    if (error != 0)
    {
        Console.Error.WriteLine($"WinSpd failed to start: Win32 {error} ({new System.ComponentModel.Win32Exception(error).Message}).");
        return 1;
    }
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; host.Shutdown(); };
    Console.WriteLine(JsonSerializer.Serialize(new { volumeId = id, productId = disk.ProductId, logical, budget, allocated = cloud?.AllocatedBytes ?? store!.AllocatedBytes, mappedChunks = cloud?.MappedChunks, cloudRead, writable }));
    if (cloud?.Writable == true)
    {
        _ = Task.Run(() =>
        {
            while (Console.ReadLine() is { } command)
            {
                if (command == "shutdown") { host.Shutdown(); break; }
                if (command != "publish") continue;
                try { Console.WriteLine(JsonSerializer.Serialize(new { published = cloud.Publish() })); }
                catch (Exception ex) { Console.WriteLine(JsonSerializer.Serialize(new { publicationError = ex.GetBaseException().Message })); }
            }
        });
    }
    host.Wait();
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"WinSpd volume not available: {error.GetBaseException().Message}");
    return 1;
}

internal sealed class ArenaDisk(ArenaChunkStore? store, CloudBlockReader? cloud, Guid id, long logicalBytes, int chunkBytes) : StorageUnitBase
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
        host.WriteProtected = cloud is { Writable: false };
        host.UnmapSupported = false;
    }

    public override void Read(byte[] buffer, ulong lba, uint blocks, bool flush, ref StorageUnitStatus status)
    {
        try
        {
            if (!TryLocate(lba, blocks, buffer.Length, ref status, out long index, out int offset)) return;
            if (cloud is not null) cloud.ReadWithinChunk(index, offset, buffer.AsSpan(0, (int)BlockBytes));
            else
            {
                if (flush) store!.FlushDurable();
                store!.ReadWithinChunk(index, offset, buffer.AsSpan(0, (int)BlockBytes));
            }
        }
        catch (IOException) { status.SetSense(0x03, 0x11); }
        catch (Exception) { status.SetSense(0x04, 0x44); }
    }

    public override void Write(byte[] buffer, ulong lba, uint blocks, bool flush, ref StorageUnitStatus status)
    {
        try
        {
            if (!TryLocate(lba, blocks, buffer.Length, ref status, out long index, out int offset)) return;
            if (cloud is not null)
            {
                if (!cloud.Writable) { status.SetSense(0x07, 0x27); return; }
                // The local payload and WAL commit satisfy FUA; explicit Flush publishes remotely.
                cloud.WriteWithinChunk(index, offset, buffer.AsSpan(0, (int)BlockBytes));
                return;
            }
            // The engine flushes payload and the WAL commit marker before returning.
            store!.WriteWithinChunk(index, offset, buffer.AsSpan(0, (int)BlockBytes));
            if (flush) store.FlushDurable();
        }
        catch (StoreCapacityException) { status.SetSense(0x0D, 0x0C); }
        catch (IOException) { status.SetSense(0x03, 0x0C); }
        catch (Exception) { status.SetSense(0x04, 0x44); }
    }

    public override void Flush(ulong lba, uint blocks, ref StorageUnitStatus status)
    {
        try
        {
            if (cloud is not null) cloud.FlushDurable();
            else store!.FlushDurable();
        }
        catch (IOException) { status.SetSense(0x03, 0x0C); }
        catch (Exception) { status.SetSense(0x04, 0x44); }
    }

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
