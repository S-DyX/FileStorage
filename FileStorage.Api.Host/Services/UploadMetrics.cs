using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace FileStorage.Api.Host.Services
{
    // One bounded set of instruments for all stores. No request or file identifiers.
    internal static class UploadMetrics
    {
        private static readonly Meter Meter = new("FileStorage.Http.Upload");
        internal static readonly Histogram<double> Queue = Duration("queue");
        internal static readonly Histogram<double> Read = Duration("read");
        internal static readonly Histogram<double> Hash = Duration("sha256");
        internal static readonly Histogram<double> Gate = Duration("publication_wait");
        internal static readonly Histogram<double> Save = Duration("small_save");
        internal static readonly Histogram<double> Stage = Duration("large_stage");
        internal static readonly Histogram<double> WriteWait = Duration("write_wait");
        internal static readonly Histogram<double> Publish = Duration("large_publish");

        private static Histogram<double> Duration(string name) => Meter.CreateHistogram<double>(name, "ms");

        internal static Timing Measure(Histogram<double> metric) => metric.Enabled ? new Timing(metric) : default;

        internal readonly struct Timing : IDisposable
        {
            private readonly Histogram<double> _metric;
            private readonly long _start;

            internal Timing(Histogram<double> metric)
            {
                _metric = metric;
                _start = Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                _metric?.Record((Stopwatch.GetTimestamp() - _start) * 1000d / Stopwatch.Frequency);
            }
        }
    }
}
