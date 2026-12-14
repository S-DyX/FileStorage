using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;

// Timestamps come from the runtime, not the thread delivering the events.
sealed class Probe : EventListener
{
    private long suspended, pause, maxPause, matched;
    private bool collected;
    private readonly Process process = Process.GetCurrentProcess();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)1);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventId == 9) // GCSuspendEEBegin
        {
            suspended = e.TimeStamp.Ticks;
            collected = false;
        }
        if (e.EventId == 1) collected = true; // GCStart
        if (e.EventId == 3 && suspended != 0) // GCRestartEEEnd
        {
            long duration = e.TimeStamp.Ticks - suspended;
            Interlocked.Add(ref pause, duration);
            if (collected) Interlocked.Add(ref matched, duration);
            if (duration > maxPause) Interlocked.Exchange(ref maxPause, duration);
            suspended = 0;
        }
    }

    [DllImport("kernel32.dll")]
    static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);

    public static string Header(string prefix) => string.Join(",", "pid,cpu_ms,cycles,alloc,heap,private,threads,handles,gen2,pause_us,pending,kernel_ms,server_gc,gen0,gen1,max_pause_us,matched_us".Split(',').Select(s => prefix + "_" + s));
    public string Sample()
    {
        process.Refresh();
        if (!QueryProcessCycleTime(process.Handle, out var cycles)) throw new InvalidOperationException();
        return $"{process.Id},{(long)process.TotalProcessorTime.TotalMilliseconds},{cycles},{GC.GetTotalAllocatedBytes()},{GC.GetTotalMemory(false)},{process.PrivateMemorySize64},{process.Threads.Count},{process.HandleCount},{GC.CollectionCount(2)},{Interlocked.Read(ref pause)/10},{ThreadPool.PendingWorkItemCount},{(long)process.PrivilegedProcessorTime.TotalMilliseconds},{(System.Runtime.GCSettings.IsServerGC ? 1 : 0)},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{Interlocked.Read(ref maxPause)/10},{Interlocked.Read(ref matched)/10}";
    }

    public static string Machine()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) throw new InvalidOperationException();
        return $"{idle},{kernel+user}";
    }

    public override void Dispose()
    {
        base.Dispose();
        process.Dispose();
    }
}

// One independent synchronous transaction per second on the same volume.
sealed class DiskProbe
{
    long count, write, read, move;
    public string Values => $"{count},{Us(write)},{Us(read)},{Us(move)}";
    static long Us(long ticks) => (long)(ticks * 1e6 / Stopwatch.Frequency);
    public async Task Run(string root, CancellationToken token)
    {
        var path = Path.Combine(root, "probe.bin");
        var data = new byte[65536];
        new Random(22).NextBytes(data);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                var t = Stopwatch.GetTimestamp();
                File.WriteAllBytes(path + ".stage", data);
                var a = Stopwatch.GetTimestamp();
                File.Move(path + ".stage", path, true);
                var b = Stopwatch.GetTimestamp();
                var result = File.ReadAllBytes(path);
                var c = Stopwatch.GetTimestamp();
                if (!data.AsSpan().SequenceEqual(result)) throw new InvalidDataException();
                write += a-t;
                move += b-a;
                read += c-b;
                count++;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { File.Delete(path); File.Delete(path + ".stage"); }
    }
}