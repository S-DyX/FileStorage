using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace FileStorage.Core
{
    internal static class PublicationMetrics
    {
        private static readonly Meter Meter = new("FileStorage.Core.Publication");
        internal static readonly Histogram<double> Move = Meter.CreateHistogram<double>("file_move", "ms");
        internal static readonly Histogram<double> Index = Meter.CreateHistogram<double>("index_update", "ms");
        internal static readonly Histogram<double> Journal = Meter.CreateHistogram<double>("journal_write", "ms");
        internal static readonly Histogram<double> Flush = Meter.CreateHistogram<double>("journal_batch", "ms");

        internal static long Start(Histogram<double> metric) => metric.Enabled ? Stopwatch.GetTimestamp() : 0;

        internal static void Record(Histogram<double> metric, long start, long end = 0)
        {
            if (start == 0) return;
            if (end == 0) end = Stopwatch.GetTimestamp();
            // A failing synchronous observer must not turn a committed move into a failed upload.
            try { metric.Record((end - start) * 1000d / Stopwatch.Frequency); }
            catch (Exception) { }
        }
    }
}