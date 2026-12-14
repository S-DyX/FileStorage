using System.Diagnostics.Metrics;

sealed class Profile : IDisposable
{
    private static readonly string[] Names = { "queue", "read", "sha256", "publication_wait", "small_save", "large_stage", "write_wait", "large_publish" };
    private static readonly long[] Total = new long[Names.Length];
    public static string Header => string.Join(",", Names.Select(n => n + "_us"));
    public static string Values() => string.Join(",", Total.Select(ns => ns / 1000));
    private readonly MeterListener listener = new();

    public Profile()
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name != "FileStorage.Http.Upload") return;
            int index = Array.IndexOf(Names, instrument.Name);
            if (index >= 0) l.EnableMeasurementEvents(instrument, index);
        };
        listener.SetMeasurementEventCallback<double>((_, ms, _, state) =>
            Interlocked.Add(ref Total[(int)state], (long)(ms * 1000000)));
        listener.Start();
    }
    public void Dispose() => listener.Dispose();
}

