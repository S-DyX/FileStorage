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

        internal static readonly Counter<long> HandleMoves = Meter.CreateCounter<long>("handle_moves");
        internal static readonly Counter<long> CompareRetries = Meter.CreateCounter<long>("comparison_retries");
        internal static readonly Counter<long> Retries = Meter.CreateCounter<long>("rename_retries");

        internal static void Count(Counter<long> counter)
        {
            if (!counter.Enabled) return;
            try { counter.Add(1); }
            catch (Exception) { }
        }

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