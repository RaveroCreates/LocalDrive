using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using LocalDriveV2.Core;
using LocalDriveV2.Core.Provider;

internal static class CloudOverlayTests
{
    public static async Task<int> RunAsync()
    {
        const int chunk = 256 * 1024;
        const long logical = 64L * 1024 * 1024;
        var root = Path.Combine(Path.GetTempPath(), "LocalDriveV2Tests", Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var cache = Path.Combine(root, "cache");
        var volume = Guid.NewGuid();
        var options = new BoundedArenaOptions(source, 64L * 1024 * 1024, logical, chunk);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var remote = new MemoryTransport();
        var expected = new Dictionary<long, (int Offset, byte[] Data)>();
        try
        {
            await using (var arena = await ArenaChunkStore.CreateAsync(options))
            {
                var original = Pattern(chunk, 31);
                arena.WriteChunk(0, original);
            }
            var originalReceipt = await ArenaCloudCheckpoint.PublishAsync(options, volume, remote, CancellationToken.None);
            var originalRoot = await remote.ReadCheckedAsync(originalReceipt);
            ContentObjectKey? currentReceipt = null;

                var cacheGeometry = BoundedArena.ComputeLayout(new BoundedArenaOptions(cache, 64L * 1024 * 1024, logical, chunk));
                var writableOptions = new BoundedArenaOptions(cache, cacheGeometry.FixedBytes + 2L * chunk + 64 * 1024, logical, chunk);
                var (reader, server, cancellation) = await OpenAsync(remote, writableOptions, volume, originalReceipt, writable: true, resume: false);
                try
                {
                    await using (reader)
                    {
                        var bytes = new byte[chunk];
                    reader.ReadWithinChunk(0, 0, bytes);
                    Require(bytes.SequenceEqual(Pattern(chunk, 31)), "writable mount reads original cloud data");

                    var changed = Pattern(chunk, 57);
                    var partial = changed.AsSpan(4093, 8192).ToArray();
                    reader.WriteWithinChunk(0, 4093, partial);
                    expected[0] = (4093, partial);
                    var readback = new byte[partial.Length];
                    reader.ReadWithinChunk(0, 4093, readback);
                    Require(readback.SequenceEqual(partial), "dirty partial write reads locally");
                    var first = Pattern(chunk, 83).AsSpan(0, 4096).ToArray();
                    reader.WriteWithinChunk(1, 0, first);
                    expected[1] = (0, first);
                    for (var index = 2; index < 8; index++)
                    {
                        var unique = new byte[4096];
                        RandomNumberGenerator.Fill(unique);
                        reader.WriteWithinChunk(index, index * 4096, unique);
                        expected[index] = (index * 4096, unique);
                    }
                    reader.FlushDurable();
                    Require(reader.PendingChunkCount == 0, "automatic sync reclaims cache after writes exceed capacity");
                    var expectedChunk = Pattern(chunk, 31);
                    partial.CopyTo(expectedChunk, 4093);
                    reader.ReadWithinChunk(0, 0, bytes);
                    Require(bytes.SequenceEqual(expectedChunk), "same mounted reader keeps modified bytes after reclaiming a formerly cached chunk");
                    currentReceipt = reader.BaseReceipt;
                    Require(currentReceipt != originalReceipt, "write creates a new immutable root");
                    var finalRootBytes = await remote.ReadCheckedAsync(currentReceipt!);
                    Require(ArenaCloudCheckpoint.ParseVerifiedMapping(finalRootBytes, options, volume, currentReceipt!).Length == 8,
                        "root contains the original chunk and all seven updated chunks");
                    }
                }
                finally { await StopServerAsync(server, cancellation); }

            var committedReceipt = CloudBlockReader.ReadBoundReceipt(writableOptions, volume);
            var currentRoot = await remote.ReadCheckedAsync(committedReceipt);
            var savedOriginalRoot = originalRoot.ToArray();
            var savedCurrentRoot = currentRoot.ToArray();
            Require(!committedReceipt.Equals(originalReceipt), "published receipt differs from prior root");
            var readOriginalAgain = await remote.ReadCheckedAsync(originalReceipt);
            Require(savedOriginalRoot.SequenceEqual(readOriginalAgain), "prior checkpoint remains recoverable");

            var (resumed, resumedServer, resumedCancellation) = await OpenAsync(remote, writableOptions, volume, committedReceipt, writable: true, resume: true);
            await using (resumed)
            {
                foreach (var (index, expectedBlock) in expected)
                {
                    var bytes = new byte[expectedBlock.Data.Length];
                    resumed.ReadWithinChunk(index, expectedBlock.Offset, bytes);
                    Require(bytes.SequenceEqual(expectedBlock.Data), $"chunk {index} survives local reopen and cloud publication");
                }
                var repeated = resumed.Publish();
                Require(repeated.Equals(committedReceipt), "repeating publication is idempotent");
            }
            await StopServerAsync(resumedServer, resumedCancellation);
            var readCurrentAgain = await remote.ReadCheckedAsync(committedReceipt);
            Require(savedCurrentRoot.SequenceEqual(readCurrentAgain), "published root remains readable after resume");

            await TestReadFailuresAsync(remote, writableOptions, volume, committedReceipt);
            await TestFullCacheRetryAsync(remote, writableOptions, volume, committedReceipt, permanent: false);
            await TestFullCacheRetryAsync(remote, writableOptions, volume, committedReceipt, permanent: true);
            await TestInterruptedPublicationAsync(remote, writableOptions, volume, committedReceipt);
            await TestPublicationOrderingAsync(remote, writableOptions, volume, committedReceipt);
            await TestShutdownBoundaryAsync(remote, writableOptions, volume, committedReceipt);
            await TestFuaLocalCommitAsync(remote, writableOptions, volume, committedReceipt);
            await TestKilledDirtyWriteAsync(remote, writableOptions, volume, committedReceipt);
            await TestReadDuringSyncAsync(remote, writableOptions, volume, committedReceipt, expected[1].Data);
            Console.WriteLine("cloud-overlay write/publish/resume/prior-root passed");
            return 25;
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (File.Exists(cache + ".cloud-base")) File.Delete(cache + ".cloud-base");
            if (File.Exists(cache + ".cloud-base.pending")) File.Delete(cache + ".cloud-base.pending");
            if (File.Exists(cache + ".cloud-receipt.json.new")) File.Delete(cache + ".cloud-receipt.json.new");
        }
    }

    private static async Task TestReadFailuresAsync(MemoryTransport remote, BoundedArenaOptions options, Guid volume, ContentObjectKey receipt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var root = await remote.ReadCheckedAsync(receipt);
        var key = ArenaCloudCheckpoint.ParseVerifiedMapping(root, options, volume, receipt)[0].Key;
        string name = Guid.NewGuid().ToString("N");
        var server = CloudBlockPipe.ServeAsync(name, options, volume, receipt, remote, (_, _) => { }, token);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(token);
            async Task Reject(ContentObjectKey requested, CloudReadFailure reason)
            {
                try
                {
                    await CloudBlockPipe.FetchAsync(pipe, requested, token);
                    throw new InvalidOperationException($"Expected a {reason} read failure");
                }
                catch (CloudReadException ex)
                {
                    Require(ex.Reason == reason && !ex.ToString().Contains("secret sentinel", StringComparison.Ordinal),
                        $"expected a sanitized {reason} reply, got {ex.Reason}");
                }
            }
            await Reject(new ContentObjectKey(new string('a', 64), key.Length), CloudReadFailure.Rejected);
            remote.ReadOverride = () => throw new UnauthorizedAccessException("secret sentinel");
            await Reject(key, CloudReadFailure.Authentication);
            remote.ReadOverride = () => throw new IOException("secret sentinel");
            await Reject(key, CloudReadFailure.Provider);
            remote.ReadOverride = () => throw new TimeoutException();
            await Reject(key, CloudReadFailure.Timeout);
            remote.ReadOverride = () => new byte[1];
            await Reject(key, CloudReadFailure.Length);
            remote.ReadOverride = () => new byte[(int)key.Length];
            await Reject(key, CloudReadFailure.Hash);
            remote.ReadOverride = null;
            var expected = await remote.ReadCheckedAsync(key);
            Require((await CloudBlockPipe.FetchAsync(pipe, key, token)).AsSpan().SequenceEqual(expected),
                "negative replies leave the pipe aligned for verified bytes");
        }
        finally
        {
            remote.ReadOverride = null;
            deadline.Cancel();
            try { await server; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    // The template has exactly one dirty slot. Hold the first PUT until the next writer is waiting.
    private static async Task TestFullCacheRetryAsync(MemoryTransport remote, BoundedArenaOptions template, Guid volume, ContentObjectKey receipt, bool permanent)
    {
        var options = template with { DirectoryPath = template.DirectoryPath + $"-pressure-{permanent}" };
        var (reader, server, cancellation) = await OpenAsync(remote, options, volume, receipt, writable: true, resume: false);
        using var reject = new SemaphoreSlim(0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        remote.BeforePut = async ct =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                entered.TrySetResult();
                await reject.WaitAsync(ct);
            }
            else if (!permanent) return;
            throw new IOException("Injected transient provider failure");
        };
        try
        {
            await using (reader)
            {
                reader.WriteWithinChunk(20, 0, Pattern(4096, 21));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var waitingThread = new Thread(() =>
                {
                    try { reader.WriteWithinChunk(21, 0, Pattern(4096, 22)); completed.SetResult(); }
                    catch (Exception error) { completed.SetException(error); }
                }) { IsBackground = true };
                waitingThread.Start();
                var writer = completed.Task;
                Require(SpinWait.SpinUntil(() => (waitingThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(5)), "second writer is blocked before the provider replies");
                Require(reader.PendingChunkCount == 1 && !writer.IsCompleted, "writer waits without holding the cache gate");
                reject.Release();
                if (permanent)
                {
                    try
                    {
                        await writer.WaitAsync(TimeSpan.FromSeconds(10));
                        throw new InvalidOperationException("Expected an explicit provider failure");
                    }
                    catch (IOException error)
                    {
                        Require(error.InnerException is CloudPutRejectedException,
                            "retry exhaustion reports the framed provider failure");
                    }
                    Require(attempts == 2 && reader.PendingChunkCount == 1 && reader.BaseReceipt == receipt,
                        "failed retry retains the dirty chunk and previous receipt");
                    return;
                }
                await writer.WaitAsync(TimeSpan.FromSeconds(10));
                Require(reader.BaseReceipt != receipt, "blocked writer resumes after a verified publication");
                reader.FlushDurable();
                Require(reader.PendingChunkCount == 0, "publication reclaims all dirty slots");
            }
        }
        finally
        {
            remote.BeforePut = null;
            await StopServerAsync(server, cancellation);
        }
    }

    private static async Task TestReadDuringSyncAsync(MemoryTransport remote, BoundedArenaOptions template, Guid volume, ContentObjectKey receipt, byte[] expected)
    {
        var options = template with { DirectoryPath = template.DirectoryPath + "-overlap" };
        var (reader, server, cancellation) = await OpenAsync(remote, options, volume, receipt, writable: true, resume: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.BeforePut = ct => { entered.TrySetResult(); return release.Task.WaitAsync(ct); };
        try
        {
            await using (reader)
            {
                Task<ContentObjectKey> sync;
                Task<byte[]> read;
                try
                {
                    reader.WriteWithinChunk(0, 0, Pattern(4096, 101));
                    sync = Task.Run(() => reader.SyncNowAsync(CancellationToken.None));
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    read = Task.Run(() =>
                    {
                        var bytes = new byte[expected.Length];
                        started.SetResult();
                        reader.ReadWithinChunk(1, 0, bytes);
                        return bytes;
                    });
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { release.TrySetResult(); }
                Require((await read.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(expected), "concurrent cold read receives its own complete reply");
                Require(await sync.WaitAsync(TimeSpan.FromSeconds(10)) != receipt && reader.PendingChunkCount == 0, "concurrent publication commits and reclaims the dirty chunk");
            }
        }
        finally
        {
            remote.BeforePut = null;
            await StopServerAsync(server, cancellation);
        }
    }

    private static async Task TestPublicationOrderingAsync(MemoryTransport remote, BoundedArenaOptions template, Guid volume, ContentObjectKey baseReceipt)
    {
        var options = template with { DirectoryPath = template.DirectoryPath + "-ordering", BudgetBytes = template.BudgetBytes + 4L * CloudBlockPipe.ChunkBytes };
        var (reader, server, cancellation) = await OpenAsync(remote, options, volume, baseReceipt, writable: true, resume: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.BeforePut = ct => { entered.TrySetResult(); return release.Task.WaitAsync(ct); };
        try
        {
            await using (reader)
            {
                var first = Pattern(CloudBlockPipe.ChunkBytes, 151);
                reader.WriteWithinChunk(50, 0, first);
                var firstPublication = Task.Run(() => reader.SyncNowAsync(CancellationToken.None));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var second = Pattern(CloudBlockPipe.ChunkBytes, 152);
                reader.WriteWithinChunk(51, 0, second);
                release.TrySetResult();
                await firstPublication.WaitAsync(TimeSpan.FromSeconds(10));
                Require(reader.PendingChunkCount == 1, "write accepted during an overlapping snapshot remains pending");
                reader.FlushDurable();
                Require(reader.PendingChunkCount == 0, "write accepted during an overlapping snapshot is published by the next flush");
            }
        }
        finally
        {
            remote.BeforePut = null;
            await StopServerAsync(server, cancellation);
            CleanupOverlay(options);
        }

        var sameHashOptions = template with { DirectoryPath = template.DirectoryPath + "-same-hash", BudgetBytes = template.BudgetBytes + 4L * CloudBlockPipe.ChunkBytes };
        (reader, server, cancellation) = await OpenAsync(remote, sameHashOptions, volume, baseReceipt, writable: true, resume: false);
        entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.BeforePut = ct => { entered.TrySetResult(); return release.Task.WaitAsync(ct); };
        try
        {
            await using (reader)
            {
                var payload = Pattern(CloudBlockPipe.ChunkBytes, 161);
                reader.WriteWithinChunk(52, 0, payload);
                var firstPublication = Task.Run(() => reader.SyncNowAsync(CancellationToken.None));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                reader.WriteWithinChunk(52, 0, payload);
                release.TrySetResult();
                await firstPublication.WaitAsync(TimeSpan.FromSeconds(10));
                Require(reader.PendingChunkCount == 1, "newer same-hash write remains pending after an older snapshot publishes");
                reader.FlushDurable();
                Require(reader.PendingChunkCount == 0, "newer same-hash write is reclaimed after its publication boundary");
            }
        }
        finally
        {
            remote.BeforePut = null;
            await StopServerAsync(server, cancellation);
            CleanupOverlay(sameHashOptions);
        }
    }

    private static async Task TestShutdownBoundaryAsync(MemoryTransport remote, BoundedArenaOptions template, Guid volume, ContentObjectKey baseReceipt)
    {
        var options = template with { DirectoryPath = template.DirectoryPath + "-shutdown-boundary" };
        var (reader, server, cancellation) = await OpenAsync(remote, options, volume, baseReceipt, writable: true, resume: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.BeforePut = ct => { entered.TrySetResult(); return release.Task.WaitAsync(ct); };
        try
        {
            await using (reader)
            {
                reader.WriteWithinChunk(53, 0, Pattern(CloudBlockPipe.ChunkBytes, 171));
                var shutdown = Task.Run(() => reader.PublishAtShutdown());
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                try
                {
                    reader.WriteWithinChunk(54, 0, Pattern(CloudBlockPipe.ChunkBytes, 172));
                    throw new InvalidOperationException("FAIL shutdown accepted a new write");
                }
                catch (IOException) { }
                release.TrySetResult();
                await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
                Require(reader.PendingChunkCount == 0, "clean shutdown drains all accepted writes");
            }
        }
        finally
        {
            remote.BeforePut = null;
            await StopServerAsync(server, cancellation);
            CleanupOverlay(options);
        }
    }

    private static async Task TestFuaLocalCommitAsync(MemoryTransport remote, BoundedArenaOptions template, Guid volume, ContentObjectKey baseReceipt)
    {
        var options = template with { DirectoryPath = template.DirectoryPath + "-fua" };
        var (reader, server, cancellation) = await OpenAsync(remote, options, volume, baseReceipt, writable: true, resume: false);
        try
        {
            await using (reader)
            {
                var payload = Pattern(4096, 181);
                reader.WriteWithinChunk(55, 4093, payload, fua: true);
                var actual = new byte[payload.Length];
                reader.ReadWithinChunk(55, 4093, actual);
                Require(actual.SequenceEqual(payload), "FUA write remains locally readable before flush");
                Require(reader.PendingChunkCount == 1, "FUA write remains locally pending until durable flush");
                reader.FlushDurable();
                Require(reader.PendingChunkCount == 0, "FUA write publishes through the existing durable flush path");
            }
        }
        finally
        {
            await StopServerAsync(server, cancellation);
            CleanupOverlay(options);
        }
    }

    private static void CleanupOverlay(BoundedArenaOptions options)
    {
        if (File.Exists(options.DirectoryPath + ".cloud-base")) File.Delete(options.DirectoryPath + ".cloud-base");
        if (File.Exists(options.DirectoryPath + ".cloud-base.pending")) File.Delete(options.DirectoryPath + ".cloud-base.pending");
        if (Directory.Exists(options.DirectoryPath)) Directory.Delete(options.DirectoryPath, recursive: true);
    }

    private static async Task TestKilledDirtyWriteAsync(MemoryTransport remote, BoundedArenaOptions template, Guid volume, ContentObjectKey baseReceipt)
    {
        var cachePath = template.DirectoryPath + "-killed";
        var options = template with { DirectoryPath = cachePath };
        var (initial, initialServer, initialCancellation) = await OpenAsync(remote, options, volume, baseReceipt, writable: true, resume: false);
        await initial.DisposeAsync();
        await StopServerAsync(initialServer, initialCancellation);

        using var child = StartDirtyChild(options, index: 40, seed: 119);
        try
        {
            var ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Require(ready == "LOCAL COMMIT ACK", "child acknowledged locally durable dirty write");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }

        var (recovered, server, cancellation) = await OpenAsync(remote, options, volume, baseReceipt, writable: true, resume: true);
        try
        {
            await using (recovered)
            {
                Require(recovered.PendingChunkCount == 1, "killed process dirty mapping replays on reopen");
                recovered.FlushDurable();
                Require(recovered.PendingChunkCount == 0, "recovered write synchronizes and releases its slot");
                var bytes = new byte[CloudBlockPipe.ChunkBytes];
                recovered.ReadWithinChunk(40, 0, bytes);
                Require(bytes.SequenceEqual(Pattern(CloudBlockPipe.ChunkBytes, 119)), "killed process data hashes back exactly");
            }
        }
        finally { await StopServerAsync(server, cancellation); }
        if (File.Exists(cachePath + ".cloud-base")) File.Delete(cachePath + ".cloud-base");
        if (File.Exists(cachePath + ".cloud-base.pending")) File.Delete(cachePath + ".cloud-base.pending");
        if (Directory.Exists(cachePath)) Directory.Delete(cachePath, recursive: true);
    }

    public static async Task DirtyChildAsync(string root, long budget, long logical, int chunk, long index, byte seed)
    {
        var data = Pattern(chunk, seed);
        await using var store = await ArenaChunkStore.OpenAsync(new BoundedArenaOptions(root, budget, logical, chunk));
        store.WriteChunk(index, data);
        Console.WriteLine("LOCAL COMMIT ACK");
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
    }

    private static Process StartDirtyChild(BoundedArenaOptions options, long index, byte seed)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path unavailable");
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--cloud-overlay-dirty-child");
        start.ArgumentList.Add(options.DirectoryPath);
        start.ArgumentList.Add((options.BudgetBytes - 64 * 1024).ToString());
        start.ArgumentList.Add(options.LogicalCapacityBytes.ToString());
        start.ArgumentList.Add(options.ChunkBytes.ToString());
        start.ArgumentList.Add(index.ToString());
        start.ArgumentList.Add(seed.ToString());
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start dirty-write child");
    }

    private static async Task TestInterruptedPublicationAsync(MemoryTransport remote, BoundedArenaOptions template, Guid volume, ContentObjectKey baseReceipt)
    {
        var cachePath = template.DirectoryPath + "-interrupted";
        var options = template with { DirectoryPath = cachePath };
        var payload = new byte[4096];
        RandomNumberGenerator.Fill(payload);
        remote.FailAfterManifestCommit = true;
        var (reader, server, cancellation) = await OpenAsync(remote, options, volume, baseReceipt, writable: true, resume: false);
        try
        {
            await using (reader)
            {
                reader.WriteWithinChunk(20, 0, payload);
                try { reader.FlushDurable(); throw new InvalidOperationException("Expected interrupted root response"); }
                catch (IOException) { }
                Require(reader.PendingChunkCount == 1, "lost root response preserves dirty data");
                Require(reader.BaseReceipt.Equals(baseReceipt), "unconfirmed root does not advance local authority");
            }
        }
        finally { await StopServerAsync(server, cancellation); }

        remote.FailAfterManifestCommit = false;
        var (resumed, resumedServer, resumedCancellation) = await OpenAsync(remote, options, volume, baseReceipt, writable: true, resume: true);
        try
        {
            await using (resumed)
            {
                Require(resumed.PendingChunkCount == 1, "interrupted publication replays dirty data after reopen");
                resumed.FlushDurable();
                Require(resumed.PendingChunkCount == 0, "retry commits root and reclaims dirty slot");
                var actual = new byte[payload.Length];
                resumed.ReadWithinChunk(20, 0, actual);
                Require(actual.SequenceEqual(payload), "retried publication preserves exact bytes");
            }
        }
        finally { await StopServerAsync(resumedServer, resumedCancellation); }
        if (File.Exists(cachePath + ".cloud-base")) File.Delete(cachePath + ".cloud-base");
        if (File.Exists(cachePath + ".cloud-base.pending")) File.Delete(cachePath + ".cloud-base.pending");
        if (Directory.Exists(cachePath)) Directory.Delete(cachePath, recursive: true);
    }

    private static async Task<(CloudBlockReader Reader, Task Server, CancellationTokenSource Cancellation)> OpenAsync(
        MemoryTransport remote, BoundedArenaOptions options, Guid volume, ContentObjectKey receipt, bool writable, bool resume)
    {
        var name = Guid.NewGuid().ToString("N");
        var cancellation = new CancellationTokenSource();
        var server = CloudBlockPipe.ServeAsync(name, options, volume, receipt, remote, (_, _) => { }, cancellation.Token, writable);
        try
        {
            var reader = await CloudBlockReader.OpenFreshAsync(name, (uint)Environment.ProcessId, options, volume, receipt, writable, resume);
            return (reader, server, cancellation);
        }
        catch
        {
            cancellation.Cancel();
            try { await server; } catch (OperationCanceledException) { }
            cancellation.Dispose();
            throw;
        }
    }

    private static async Task StopServerAsync(Task server, CancellationTokenSource cancellation)
    {
        cancellation.Cancel();
        try { await server.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        cancellation.Dispose();
    }

    private static ContentObjectKey ReadReceipt(string path)
    {
        using var stream = File.OpenRead(path);
        return System.Text.Json.JsonSerializer.Deserialize<ContentObjectKey>(stream) ?? throw new InvalidDataException("Missing published receipt");
    }

    private static byte[] Pattern(int count, byte seed)
    {
        var data = new byte[count];
        for (var i = 0; i < data.Length; i++) data[i] = unchecked((byte)(seed + i * 31));
        return data;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + message);
    }

    private sealed class MemoryTransport : IObjectTransport
    {
        private readonly ConcurrentDictionary<ContentObjectKey, byte[]> _objects = new();
        public bool FailAfterManifestCommit { get; set; }
        public Func<CancellationToken, Task>? BeforePut { get; set; }
        public Func<ReadOnlyMemory<byte>>? ReadOverride { get; set; }

        public Task<ReadOnlyMemory<byte>> ReadRangeAsync(ContentObjectKey key, long offset, int length, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (ReadOverride is { } read) return Task.FromResult(read());
            if (!_objects.TryGetValue(key, out var bytes) || offset < 0 || length < 0 || offset > bytes.Length || length > bytes.Length - offset)
                throw new IOException("Object or range unavailable");
            return Task.FromResult<ReadOnlyMemory<byte>>(bytes.AsMemory((int)offset, length).ToArray());
        }

        public async Task PutAsync(ContentObjectKey key, ReadOnlyMemory<byte> content, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (BeforePut is { } beforePut) await beforePut(ct);
            var bytes = content.ToArray();
            if (bytes.Length != key.Length || Convert.ToHexStringLower(SHA256.HashData(bytes)) != key.Sha256)
                throw new StoreIntegrityException("Content key mismatch");
            if (!_objects.TryAdd(key, bytes) && !_objects[key].AsSpan().SequenceEqual(bytes))
                throw new StoreIntegrityException("Immutable key collision");
            if (FailAfterManifestCommit && bytes.Length < 256 * 1024)
            {
                FailAfterManifestCommit = false;
                throw new IOException("Injected lost manifest response after remote commit");
            }
        }

        public Task DeleteUnreferencedAsync(ContentObjectKey key, ObjectOwnership ownership, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async Task<byte[]> ReadCheckedAsync(ContentObjectKey key)
        {
            var bytes = await ReadRangeAsync(key, 0, checked((int)key.Length));
            if (Convert.ToHexStringLower(SHA256.HashData(bytes.Span)) != key.Sha256) throw new StoreIntegrityException("Remote hash mismatch");
            return bytes.ToArray();
        }
    }
}
