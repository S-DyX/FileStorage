using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;

// Timestamps come from the runtime, not the thread delivering the events.
sealed class Probe : EventListener
{
    private long suspended, pause, maxPause, matched;
    private long starts, stops, retire, adjustments;
    private bool collected;
    private readonly Process process = Process.GetCurrentProcess();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x10001);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        switch (e.EventId)
        {
            case 50: Interlocked.Increment(ref starts); return; // ThreadPoolWorkerThreadStart
            case 51: Interlocked.Increment(ref stops); return;
            case 52: Interlocked.Increment(ref retire); return;
            case 55: Interlocked.Increment(ref adjustments); return;
        }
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
    static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);

    public static string Header(string prefix) => string.Join(",", "pid,cpu_ms,cycles,alloc,heap,private,threads,handles,gen2,pause_us,pending,kernel_ms,server_gc,gen0,gen1,max_pause_us,matched_us,pool,worker_starts,worker_stops,worker_retire,adjustments,timers".Split(',').Select(s => prefix + "_" + s));
    public string Sample()
    {
        process.Refresh();
        if (!QueryProcessCycleTime(process.Handle, out var cycles)) throw new InvalidOperationException();
        return $"{process.Id},{(long)process.TotalProcessorTime.TotalMilliseconds},{cycles},{GC.GetTotalAllocatedBytes()},{GC.GetTotalMemory(false)},{process.PrivateMemorySize64},{process.Threads.Count},{process.HandleCount},{GC.CollectionCount(2)},{Interlocked.Read(ref pause)/10},{ThreadPool.PendingWorkItemCount},{(long)process.PrivilegedProcessorTime.TotalMilliseconds},{(System.Runtime.GCSettings.IsServerGC ? 1 : 0)},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{Interlocked.Read(ref maxPause)/10},{Interlocked.Read(ref matched)/10},{ThreadPool.ThreadCount},{starts},{stops},{retire},{adjustments},{System.Threading.Timer.ActiveCount}";
    }

    public override void Dispose()
    {
        base.Dispose();
        process.Dispose();
    }
}

