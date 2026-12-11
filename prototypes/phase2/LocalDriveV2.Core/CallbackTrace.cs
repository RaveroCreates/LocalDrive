using System.Diagnostics;

namespace LocalDriveV2.Core;

public sealed class CallbackTrace : IDisposable
{
    public enum Phase { Local, Journal, Transport, SyncWait }

    private static readonly bool Enabled = Environment.GetEnvironmentVariable("LDV2_TRACE_CALLBACKS") == "1";
    private static readonly AsyncLocal<CallbackTrace?> Current = new();
    private readonly long[] _ticks = new long[4];
    private readonly long _started = Stopwatch.GetTimestamp();
    private static int _failures;
    private static long _publicationEvents;
    private static readonly object PublicationGate = new();
    public static bool PublicationEnabled { get; } = Environment.GetEnvironmentVariable("LDV2_TRACE_PUBLICATION") == "1";

    public static void Publication(string stage, string detail = "")
    {
        if (!PublicationEnabled) return;
        try
        {
            lock (PublicationGate)
            {
                long number = ++_publicationEvents;
                Console.Error.WriteLine($"publication event={number} ticks={Stopwatch.GetTimestamp()} stage={stage} tid={Environment.CurrentManagedThreadId} {detail}");
            }
        }
        catch (IOException) { /* Trace must not change durability behavior. */ }
    }

    public static CallbackTrace? Begin()
    {
        if (!Enabled) return null;
        return Current.Value = new CallbackTrace();
    }

    internal static Measurement Measure(Phase phase) => new(Current.Value, phase);

    internal readonly struct Measurement(CallbackTrace? trace, Phase phase) : IDisposable
    {
        private readonly long _started = trace is null ? 0 : Stopwatch.GetTimestamp();

        public void Dispose()
        {
            if (trace is not null) Interlocked.Add(ref trace._ticks[(int)phase], Stopwatch.GetTimestamp() - _started);
        }
    }

    public void Failure(string operation, ulong lba, uint blocks, bool flush, byte key, byte asc, Exception error,
        (long Occupied, long? Dirty, long? FreeDirty)? cache)
    {
        long elapsed = Stopwatch.GetTimestamp() - _started;
        if (Interlocked.Increment(ref _failures) > 8) return;
        try
        {
            var phases = string.Join(' ', Enum.GetValues<Phase>().Select(p => $"{p}_us={Microseconds(Interlocked.Read(ref _ticks[(int)p]))}"));
            var stack = new List<string>();
            for (Exception? item = error; item is not null && stack.Count < 4; item = item.InnerException)
            {
                var frames = new StackTrace(item, false).GetFrames().Take(8).Select(frame =>
                {
                    var method = frame.GetMethod();
                    return $"{method?.DeclaringType?.FullName}.{method?.Name}";
                });
                // Exception messages and source locations may contain signed URLs or credentials.
                string kind = item is Provider.CloudReadException read ? $"/{read.Reason}" : "";
                stack.Add($"{item.GetType().Name}/0x{item.HResult:X8}{kind}: {string.Join(" <- ", frames)}");
            }
            string line = $"winspd callback failure op={operation} lba={lba} blocks={blocks} bytes={(long)blocks * 4096} fua={flush} elapsed_us={Microseconds(elapsed)} " +
                $"status=CHECK_CONDITION/{key:X2}/{asc:X2}/00 occupied_bytes={cache?.Occupied.ToString() ?? "unknown"} dirty_slots={cache?.Dirty?.ToString() ?? "unknown"} free_dirty_slots={cache?.FreeDirty?.ToString() ?? "unknown"} " +
                $"timings=inclusive {phases} exceptions={string.Join(" | ", stack)}";
            ThreadPool.UnsafeQueueUserWorkItem(static text => { try { Console.Error.WriteLine(text); } catch (Exception) { } }, line, preferLocal: false);
        }
        catch (Exception) { /* Diagnostics cannot change the device response. */ }
    }

    private static long Microseconds(long ticks) => (long)(ticks * (1_000_000.0 / Stopwatch.Frequency));

    public void Dispose() => Current.Value = null;
}
