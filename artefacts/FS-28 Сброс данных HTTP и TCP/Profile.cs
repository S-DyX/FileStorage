using System.Diagnostics.Metrics;

sealed class Profile : IDisposable
{
    private static readonly string[] Names = { "queue", "read", "sha256", "publication_wait", "small_save", "large_stage", "write_wait", "large_publish", "file_move", "index_update", "journal_write", "journal_batch", "block_copy", "block_flush", "checkpoint", "group_flush", "block_write", "block_flush_wait" };
    private static readonly long[] Total = new long[Names.Length];
    private static readonly long[] Counts = new long[Names.Length];
    static long handles, retries, records;
    private static readonly string Crash = Environment.GetEnvironmentVariable("FS28_CRASH");
    private static void StopAt(string metric)
    {
        if (Crash != metric || Environment.GetEnvironmentVariable("FS28_TEST_ROOT") == null) return;
        Console.WriteLine("CRASH " + metric);
        Console.Out.Flush();
        System.Diagnostics.Process.GetCurrentProcess().Kill();
    }
    public static string Header => "handle_moves,rename_retries,group_records," + string.Join(",", Names.Select(n => n + "_us," + n + "_count"));
    public static string Values() => $"{handles},{retries},{records}," + string.Join(",", Names.Select((_, i) => $"{Interlocked.Read(ref Total[i])/1000},{Interlocked.Read(ref Counts[i])}"));
    private readonly MeterListener listener = new();

    public Profile()
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name is not ("FileStorage.Http.Upload" or "FileStorage.Core.Publication")) return;
            if (instrument.Name is "handle_moves" or "rename_retries" or "group_records") l.EnableMeasurementEvents(instrument);
            int index = Array.IndexOf(Names, instrument.Name);
            if (index >= 0) l.EnableMeasurementEvents(instrument, index);
        };
        listener.SetMeasurementEventCallback<double>((instrument, ms, _, state) =>
        {
            StopAt(instrument.Name);
            Interlocked.Add(ref Total[(int)state], (long)(ms * 1000000));
            Interlocked.Increment(ref Counts[(int)state]);
        });
        listener.SetMeasurementEventCallback<long>((metric, value, _, _) =>
        {
            if (metric.Name == "group_records") Interlocked.Add(ref records, value);
            if (metric.Name == "handle_moves") Interlocked.Add(ref handles, value);
            if (metric.Name == "rename_retries") Interlocked.Add(ref retries, value);
        });
        listener.Start();
    }
    public void Dispose() => listener.Dispose();
}

