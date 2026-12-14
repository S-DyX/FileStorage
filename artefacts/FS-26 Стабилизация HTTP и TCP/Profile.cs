using System.Diagnostics.Metrics;

sealed class Profile : IDisposable
{
    private static readonly string[] Names = { "queue", "read", "sha256", "publication_wait", "small_save", "large_stage", "write_wait", "large_publish", "file_move", "index_update", "journal_write", "journal_batch", "block_copy", "block_flush", "checkpoint" };
    private static readonly long[] Total = new long[Names.Length];
    private static readonly long[] Counts = new long[Names.Length];
    static long handles, retries;
    public static string Header => "handle_moves,rename_retries," + string.Join(",", Names.Select(n => n + "_us," + n + "_count"));
    public static string Values() => $"{handles},{retries}," + string.Join(",", Names.Select((_, i) => $"{Interlocked.Read(ref Total[i])/1000},{Interlocked.Read(ref Counts[i])}"));
    private readonly MeterListener listener = new();

    public Profile()
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name is not ("FileStorage.Http.Upload" or "FileStorage.Core.Publication")) return;
            if (instrument.Name is "handle_moves" or "rename_retries") l.EnableMeasurementEvents(instrument);
            int index = Array.IndexOf(Names, instrument.Name);
            if (index >= 0) l.EnableMeasurementEvents(instrument, index);
        };
        listener.SetMeasurementEventCallback<double>((_, ms, _, state) =>
        {
            Interlocked.Add(ref Total[(int)state], (long)(ms * 1000000));
            Interlocked.Increment(ref Counts[(int)state]);
        });
        listener.SetMeasurementEventCallback<long>((metric, value, _, _) =>
        {
            if (metric.Name == "handle_moves") Interlocked.Add(ref handles, value);
            if (metric.Name == "rename_retries") Interlocked.Add(ref retries, value);
        });
        listener.Start();
    }
    public void Dispose() => listener.Dispose();
}

