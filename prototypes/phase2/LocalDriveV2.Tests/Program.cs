using LocalDriveV2.Core;

if (args is ["--arena-crash-child", var childRoot, var childChunk, var childBoundary])
{
    await ArenaStoreTests.ChildAsync(childRoot, int.Parse(childChunk), childBoundary);
    return;
}
if (args is ["--cloud-overlay-dirty-child", var overlayRoot, var overlayBudget, var overlayLogical, var overlayChunk, var overlayIndex, var overlaySeed])
{
    await CloudOverlayTests.DirtyChildAsync(overlayRoot, long.Parse(overlayBudget), long.Parse(overlayLogical), int.Parse(overlayChunk), long.Parse(overlayIndex), byte.Parse(overlaySeed));
    return;
}
if (args is ["--suite", "cloud-overlay"])
{
    var overlayAssertions = await CloudOverlayTests.RunAsync();
    Console.WriteLine($"PASS suite=cloud-overlay assertions={overlayAssertions}");
    return;
}

if (args is ["--profile-local-writes"])
{
    var profileRoot = Temp();
    try
    {
        await using var store = await ArenaChunkStore.CreateAsync(new(profileRoot, 64L << 20, 1L << 30, 256 << 10));
        var sector = new byte[4096];
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 300; i++)
        {
            sector[0] = (byte)i;
            store.WriteWithinChunk(i % 8, 4096, sector);
            store.FlushDurable();
        }
        var elapsed = timer.Elapsed.TotalMilliseconds;
        var m = store.GetWriteMetrics();
        Assert(m.Writes == 300 && m.OccupiedBytes == 8 * (256 << 10) && store.ReadChunk(3)[4096] == unchecked((byte)299), "profile data and accounting");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { m.Writes, m.OccupiedBytes, elapsed,
            copyMs = m.Copy.TotalMilliseconds, payloadAndFlushMs = m.DataIo.TotalMilliseconds,
            walAndFlushMs = m.Journal.TotalMilliseconds, checkpointMs = m.Checkpoint.TotalMilliseconds,
            flushMs = m.ExplicitFlush.TotalMilliseconds, allocatedBytes = store.AllocatedBytes }));
    }
    finally { Directory.Delete(profileRoot, true); }
    return;
}

var suite = "core"; var chunks = new[] { 262144, 1048576, 4194304, 16777216 }; var largeArena = false;
for (var i = 0; i < args.Length; i++) { if (args[i] == "--suite" && ++i < args.Length) suite = args[i]; else if (args[i] == "--chunks" && ++i < args.Length) chunks = args[i].Split(',').Select(int.Parse).ToArray(); else if (args[i] == "--arena-1g") largeArena = true; else throw new ArgumentException("Unsupported argument"); }
if (suite is not ("core" or "recovery" or "arena" or "arena-store" or "all")) throw new ArgumentException("Unsupported suite");
var passed = 0;
foreach (var chunk in chunks) { if (suite is "core" or "all") passed += await CoreTests(chunk); if (suite is "recovery" or "all") passed += await RecoveryTests(chunk); if (suite is "arena" or "all") passed += await ArenaTests(chunk, largeArena); if (suite is "arena-store" or "all") passed += await ArenaStoreTests.RunAsync(chunk); }
Console.WriteLine($"PASS suite={suite} assertions={passed} chunks={string.Join(',', chunks)}");

static async Task<int> ArenaTests(int chunk, bool large)
{
    var root = Temp();
    try
    {
        var options = new BoundedArenaOptions(root, (large ? 1024L : 64L) * 1024 * 1024, 150L * 1024 * 1024 * 1024, chunk);
        var layout = BoundedArena.ComputeLayout(options);
        Assert(layout.SlotCount == (options.BudgetBytes - layout.FixedBytes) / chunk, "budget slot count");
        var invalid = Path.Combine(Path.GetTempPath(), "LocalDriveV2Tests", Guid.NewGuid().ToString("N"));
        var impossible = new BoundedArenaOptions(invalid, layout.FixedBytes - 1, options.LogicalCapacityBytes, chunk);
        await AssertThrows<ArgumentOutOfRangeException>(() => BoundedArena.CreateAsync(impossible), "reject impossible before files");
        Assert(!Directory.Exists(invalid), "invalid creates no path");
        await AssertThrows<OperationCanceledException>(() => BoundedArena.CreateAsync(options, new CancellationToken(canceled: true)), "cancel before creating arena");
        Assert(Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any(), "cancellation preserves caller directory");
        await using (var arena = await BoundedArena.CreateAsync(options))
        {
            Assert(arena.Layout == layout && arena.Allocation.AllocatedBytes >= layout.FileBytes && arena.Allocation.AllocatedBytes <= options.BudgetBytes && !arena.Allocation.IsSparse && !arena.Allocation.IsCompressed, "physical NTFS allocation within arena budget");
            await arena.WriteAtAsync(layout.FileBytes - 1, new byte[] { 7 });
            await AssertThrows<ArgumentOutOfRangeException>(async () => await arena.WriteAtAsync(layout.FileBytes, new byte[] { 1 }), "bounded write");
        }
        File.WriteAllText(Path.Combine(root, "unexpected.sidecar"), "owned scope");
        await AssertThrows<IOException>(() => BoundedArena.OpenAsync(options), "unexpected sidecar");
        File.Delete(Path.Combine(root, "unexpected.sidecar"));
        await using var reopened = await BoundedArena.OpenAsync(options);
        var measured = reopened.RequeryAllocation().AllocatedBytes;
        Assert(measured >= layout.FileBytes && measured <= options.BudgetBytes, "reopen allocation evidence");
        Console.WriteLine($"arena chunk={chunk} budget={options.BudgetBytes} allocated={measured}");
        return 9;
    }
    finally { Cleanup(root); }
}

static async Task<int> CoreTests(int chunk)
{
    var root = Temp(); var stream = Guid.NewGuid(); var options = new StoreOptions(root, 4 * 1024 * 1024, 150L * 1024 * 1024 * 1024, chunk);
    try
    {
        var source = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        await using (var store = await ChunkStore.OpenAsync(options)) { await store.CommitAsync(new StoreTransaction(new object[] { new WriteExtent(stream, 1024, source), new ResizeStream(stream, 2048), new PutMetadata("name", "ok"u8.ToArray()) })); source[0] = 99; var read = new byte[32]; Assert(await store.ReadAsync(stream, 1024, read) == 32 && read[0] == 0, "owned write"); Assert(store.GetLength(stream) == 2048 && store.ReadMetadata("name")!.SequenceEqual("ok"u8.ToArray()), "state"); await store.CommitAsync(new StoreTransaction(new object[] { new ResizeStream(stream, 1028) })); var hole = new byte[32]; await store.ReadAsync(stream, 1024, hole); Assert(hole[4] == 0, "resize clips"); await store.CommitAsync(new StoreTransaction(new object[] { new ResizeStream(stream, 2048) })); var zeros = new byte[32]; await store.ReadAsync(stream, 1028, zeros); Assert(zeros.All(x => x == 0), "reextend holes"); }
        await using (var reopened = await ChunkStore.OpenAsync(options)) { var read = new byte[32]; Assert(await reopened.ReadAsync(stream, 1024, read) == 32 && read[0] == 0 && read.Select((x, i) => i < 4 || x == 0).All(x => x), "reopen resize"); var exact = Enumerable.Repeat((byte)7, 1024 * 1024).ToArray(); var exactStream = Guid.NewGuid(); await reopened.CommitAsync(new StoreTransaction(new object[] { new WriteExtent(exactStream, 0, exact) })); var exactRead = new byte[exact.Length]; Assert(await reopened.ReadAsync(exactStream, 0, exactRead) == exact.Length && exactRead.SequenceEqual(exact), "exact 1 MiB"); }
        await using (var reopened = await ChunkStore.OpenAsync(options)) { Assert(reopened.GetLength(stream) == 2048, "second reopen"); }
        return 7;
    }
    finally { Directory.Delete(root, true); }
}

static async Task<int> RecoveryTests(int chunk)
{
    var root = Temp(); var stream = Guid.NewGuid(); var options = new StoreOptions(root, 4 * 1024 * 1024, 150L * 1024 * 1024 * 1024, chunk);
    try
    {
        await using (var store = await ChunkStore.OpenAsync(options)) { await store.CommitAsync(new StoreTransaction(new object[] { new WriteExtent(stream, 0, "durable"u8.ToArray()), new PutMetadata("k", "v"u8.ToArray()) })); try { await using var conflict = await ChunkStore.OpenAsync(options); throw new Exception("exclusive writer"); } catch (WriterConflictException) { } }
        await File.AppendAllBytesAsync(Path.Combine(root, "journal.bin"), new byte[] { 0x4a, 0x56, 0x44 });
        await using (var reopened = await ChunkStore.OpenAsync(options)) { var data = new byte[7]; Assert(await reopened.ReadAsync(stream, 0, data) == 7 && data.SequenceEqual("durable"u8.ToArray()), "torn tail"); await reopened.CommitAsync(new StoreTransaction(new object[] { new WriteExtent(stream, 7, "next"u8.ToArray()) })); }
        await using (var second = await ChunkStore.OpenAsync(options)) { var data = new byte[11]; Assert(await second.ReadAsync(stream, 0, data) == 11 && data.SequenceEqual("durablenext"u8.ToArray()), "append after recovery"); }
        var bytes = await File.ReadAllBytesAsync(Path.Combine(root, "journal.bin")); bytes[^1] ^= 1; await File.WriteAllBytesAsync(Path.Combine(root, "journal.bin"), bytes); await AssertThrows<StoreIntegrityException>(() => ChunkStore.OpenAsync(options), "complete corruption fails closed"); Assert((await File.ReadAllBytesAsync(Path.Combine(root, "journal.bin"))).SequenceEqual(bytes), "corrupt journal preserved");
        await ConcurrentCommits(chunk);
        return 6;
    }
    finally { Cleanup(root); }
}
static async Task ConcurrentCommits(int chunk)
{
    var root = Temp(); var stream = Guid.NewGuid(); var options = new StoreOptions(root, 4 * 1024 * 1024, 150L * 1024 * 1024 * 1024, chunk);
    try
    {
        byte[] payload = Enumerable.Repeat((byte)7, 1024 * 1024).ToArray();
        await using (var store = await ChunkStore.OpenAsync(options))
        {
            var writes = Enumerable.Range(0, 16).Select(i => store.CommitAsync(new StoreTransaction(new object[] { new WriteExtent(stream, (long)i * 1024 * 1024, i < 2 ? payload : new byte[] { (byte)i }) }))).ToArray();
            await Task.WhenAll(writes);
        }
        await using var reopened = await ChunkStore.OpenAsync(options);
        var last = new byte[1];
        Assert(await reopened.ReadAsync(stream, 15L * 1024 * 1024, last) == 1 && last[0] == 15, "concurrent commits survive reopen");
    }
    finally { Directory.Delete(root, true); }
}

static void Cleanup(string root) { for (var i = 0; i < 10; i++) { try { Directory.Delete(root, true); return; } catch (IOException) { GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(25); } } Directory.Delete(root, true); }
static string Temp() { var root = Path.Combine(Path.GetTempPath(), "LocalDriveV2Tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); return root; }
static void Assert(bool condition, string name) { if (!condition) throw new Exception($"FAIL {name}"); }
static async Task AssertThrows<T>(Func<Task> action, string name) where T : Exception { try { await action(); throw new Exception($"FAIL {name}"); } catch (T) { } }
