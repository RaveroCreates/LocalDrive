using System.Diagnostics;
using System.Reflection;
using LocalDriveV2.Core;

internal static class ArenaStoreTests
{
    public static async Task<int> RunAsync(int chunkBytes)
    {
        var root = Path.Combine(Path.GetTempPath(), "LocalDriveV2Tests", Guid.NewGuid().ToString("N"));
        var options = Options(root, chunkBytes);
        try
        {
            await KillAtBoundaryAsync(root, chunkBytes, "wal", "ACK 4", "WAL BODY FLUSHED");
            var last = options.LogicalCapacityBytes / chunkBytes - 1;
            long saturatedBytes;
            await using (var store = await ReopenAfterKillAsync(options))
            {
                Require(store.Sequence == 4, "recovered sequence after child kill");
                Require(store.ReadChunk(0).All(b => b == 4), "recovered overwritten slot");
                Require(store.ReadChunk(last).All(b => b == 2), "recovered untouched slot at end of 150 GiB logical stream");
                Require(store.ReadChunk(8).All(b => b == 0), "unwritten chunk is a hole");
                saturatedBytes = store.AllocatedBytes;
                Require(saturatedBytes <= options.BudgetBytes, "physical bound on recovered arena");
                try { store.WriteChunk(9, Payload(chunkBytes, 8)); throw new Exception("expected capacity rejection"); }
                catch (StoreCapacityException) { }
                Require(store.Sequence == 4, "no published sequence on rejected write");
                Require(store.WriteChunk(last, Payload(chunkBytes, 5)) == 5, "overwrite can reuse scratch slot");
            }
            await KillAtBoundaryAsync(root, chunkBytes, "checkpoint", "ACK 5", "FIRST SUPERBLOCK FLUSHED");
            await using (var store = await ReopenAfterKillAsync(options))
            {
                Require(store.ReadChunk(last).All(b => b == 5), "checkpoint handover preserves acknowledged reuse");
                store.Checkpoint();
                Require(store.WriteChunk(0, Payload(chunkBytes, 6)) == 6, "write after second checkpoint handover");
            }
            var assertions = 16;
            await using (var store = await ArenaChunkStore.OpenAsync(options))
            {
                Require(store.ReadChunk(0).All(b => b == 6), "reused WAL epoch remains readable");
                Require(store.AllocatedBytes == saturatedBytes, "arena allocation stays fixed across recovery and reuse");
                if (chunkBytes == 262144)
                {
                    var replacement = Payload(chunkBytes, 42);
                    for (var i = 0; i < 260; i++) store.WriteChunk(0, replacement);
                }
            }
            if (chunkBytes == 262144)
            {
                await using var store = await ArenaChunkStore.OpenAsync(options);
                Require(store.Sequence == 266 && store.ReadChunk(0).All(b => b == 42), "automatic WAL rollover preserves acknowledgments");
                Require(store.AllocatedBytes == saturatedBytes, "automatic WAL rollover does not grow the arena");
                assertions += 2;
            }
            Console.WriteLine($"arena-store chunk={chunkBytes} allocated={saturatedBytes} budget={options.BudgetBytes} kill-boundaries=2");
            return assertions;
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    public static async Task ChildAsync(string root, int chunkBytes, string boundary)
    {
        var options = Options(root, chunkBytes);
        if (boundary == "checkpoint")
        {
            await using var recovered = await ArenaChunkStore.OpenAsync(options);
            Console.WriteLine($"ACK {recovered.Sequence}");
            recovered.OnFirstSuperblockFlushed = () => Stop("FIRST SUPERBLOCK FLUSHED");
            recovered.Checkpoint();
            throw new InvalidOperationException("Crash fixture should have been terminated during checkpoint publication");
        }
        if (boundary != "wal") throw new ArgumentException("Unknown crash boundary", nameof(boundary));
        await using var store = await ArenaChunkStore.CreateAsync(options);
        store.WriteChunk(0, Payload(chunkBytes, 1));
        store.WriteChunk(options.LogicalCapacityBytes / chunkBytes - 1, Payload(chunkBytes, 2));
        store.WriteChunk(0, Payload(chunkBytes, 3));
        store.Checkpoint();
        var seq = store.WriteChunk(0, Payload(chunkBytes, 4));
        Console.WriteLine($"ACK {seq}");
        store.OnWalBodyFlushed = () => Stop("WAL BODY FLUSHED");
        store.WriteChunk(0, Payload(chunkBytes, 99));
        throw new InvalidOperationException("Crash fixture should have been terminated before commit");
    }

    private static void Stop(string point)
    {
        Console.WriteLine(point);
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
    }

    private static async Task KillAtBoundaryAsync(string root, int chunkBytes, string boundary, string ack, string atBoundary)
    {
        using var child = StartChild(root, chunkBytes, boundary);
        try
        {
            var observed = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Require(observed == ack, $"child acknowledged {ack}: {observed}");
            observed = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Require(observed == atBoundary, $"child reached {atBoundary}: {observed}");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task<ArenaChunkStore> ReopenAfterKillAsync(BoundedArenaOptions options)
    {
        // A terminated Windows child can have handles still closing; retry only sharing violations.
        for (var attempt = 0; ; attempt++)
        {
            try { return await ArenaChunkStore.OpenAsync(options); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32 && attempt < 20)
            {
                await Task.Delay(50);
            }
        }
    }

    private static BoundedArenaOptions Options(string root, int chunkBytes)
    {
        const long logical = 150L * 1024 * 1024 * 1024;
        var minimum = BoundedArena.ComputeLayout(new(root, 128L * 1024 * 1024, logical, chunkBytes)).FixedBytes;
        return new(root, minimum + 3L * chunkBytes, logical, chunkBytes);
    }

    private static Process StartChild(string root, int chunkBytes, string boundary)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Process path unavailable");
        var start = new ProcessStartInfo(path) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--arena-crash-child");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(chunkBytes.ToString());
        start.ArgumentList.Add(boundary);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not launch crash fixture");
    }

    private static byte[] Payload(int bytes, byte value)
    {
        var data = new byte[bytes];
        data.AsSpan().Fill(value);
        return data;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
