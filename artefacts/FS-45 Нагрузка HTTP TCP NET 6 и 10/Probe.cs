using System.Diagnostics.Metrics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;

// Timestamps come from the runtime, not the thread delivering the events.
sealed class Probe : EventListener
{
    private long suspended, pause, maxPause, matched;
    private long starts, stops, retire, adjustments;
    private bool collected;
    private readonly ConcurrentQueue<string> lifecycle = new();
    private readonly MeterListener meter = new();
    private long blocked, waits, maxWait, dataTime, dataCalls, groupTime, groupCalls, dataWorkers, groupWorkers;
    public Probe()
    {
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "FileStorage.Http.Upload" && instrument.Name is "block_flush" or "group_flush")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<double>((instrument, value, tags, state) =>
        {
            if (instrument.Name == "block_flush")
            {
                Interlocked.Increment(ref dataCalls);
                Interlocked.Add(ref dataTime, (long)(value*1000));
                if (Thread.CurrentThread.IsThreadPoolThread) Interlocked.Increment(ref dataWorkers);
            }
            else
            {
                Interlocked.Increment(ref groupCalls);
                Interlocked.Add(ref groupTime, (long)(value*1000));
                if (Thread.CurrentThread.IsThreadPoolThread) Interlocked.Increment(ref groupWorkers);
            }
        });
        meter.Start();
    }
    private readonly Process process = Process.GetCurrentProcess();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x14001);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventId == 205 && e.PayloadNames?.Contains("NumHeaps") == true)
            Console.Error.WriteLine($"pid={Environment.ProcessId} gc_heaps={e.Payload[e.PayloadNames.IndexOf("NumHeaps")]}");
        if (e.EventId is 50 or 51 or 52 or 55 or 85 or 86 && lifecycle != null && lifecycle.Count < 100000)
            lifecycle.Enqueue($"{e.TimeStamp:O},{e.OSThreadId},{e.EventId},{e.EventName}," +
                string.Join("|", e.Payload.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture))));
        if (e.EventId == 91 && e.Payload?.LastOrDefault() is double ns)
        {
            long us = (long)(ns/1000);
            Interlocked.Increment(ref waits);
            Interlocked.Add(ref blocked, us);
            if (us > maxWait) Interlocked.Exchange(ref maxWait, us);
        }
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

    public static string Header(string prefix) => string.Join(",", "pid,cpu_ms,cycles,alloc,heap,private,threads,handles,gen2,pause_us,pending,kernel_ms,server_gc,gen0,gen1,max_pause_us,matched_us,pool,worker_starts,worker_stops,worker_retire,adjustments,timers,contentions,contention_us,max_contention_us,data_calls,data_us,data_on_pool,group_calls,group_us,group_on_pool,committed,fragmented".Split(',').Select(s => prefix + "_" + s));
    public string Sample()
    {
        process.Refresh();
        if (!QueryProcessCycleTime(process.Handle, out var cycles)) throw new InvalidOperationException();
        return $"{process.Id},{(long)process.TotalProcessorTime.TotalMilliseconds},{cycles},{GC.GetTotalAllocatedBytes()},{GC.GetTotalMemory(false)},{process.PrivateMemorySize64},{process.Threads.Count},{process.HandleCount},{GC.CollectionCount(2)},{Interlocked.Read(ref pause)/10},{ThreadPool.PendingWorkItemCount},{(long)process.PrivilegedProcessorTime.TotalMilliseconds},{(System.Runtime.GCSettings.IsServerGC ? 1 : 0)},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{Interlocked.Read(ref maxPause)/10},{Interlocked.Read(ref matched)/10},{ThreadPool.ThreadCount},{starts},{stops},{retire},{adjustments},{System.Threading.Timer.ActiveCount},{waits},{blocked},{maxWait},{dataCalls},{dataTime},{dataWorkers},{groupCalls},{groupTime},{groupWorkers},{GC.GetGCMemoryInfo().TotalCommittedBytes},{GC.GetGCMemoryInfo().FragmentedBytes}";
    }

    public override void Dispose()
    {
        base.Dispose();
        meter.Dispose();
        process.Dispose();
        if (Environment.GetEnvironmentVariable("FS45_LABEL") is string label)
            File.WriteAllLines($"{label}-{Environment.ProcessId}.csv", lifecycle.Prepend("time,os_thread,event_id,event,payload"));
    }
}

