using FileStorage.Core;
using System.Diagnostics;
using System.Globalization;
using Storage = FileStorage.Core.FileStorage;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool stress = args.Contains("--stress");
ThreadPool.GetMinThreads(out int workers, out int io);
ThreadPool.SetMinThreads(Math.Max(stress ? 128 : 64, workers), io);
Console.WriteLine("workers,keys,attempts,errors,successful_ops_s,p95_ms,index_mismatch,temps");
foreach (int parallel in stress ? new[] { 128 } : new[] { 8, 64 })
foreach (int keys in new[] { parallel, 4 })
{
    string root = Path.Combine(Path.GetTempPath(), "fs32-" + Guid.NewGuid().ToString("N"));
    try
    {
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        using var store = new Storage("docs", settings, new FileStorageVirtual(), null);
        string Id(int k, int v) => k.ToString("x6") + v;
        for (int i = 0; i < keys; i++) store.Save(new byte[64], Id(i, 0));
        _ = store.GetCount();
        int n = (stress ? 32768 : 1536) / parallel;
        var times = new double[n * parallel];
        int errors = 0;
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, parallel).Select(async w =>
        {
            string a = Id(w % keys, 0), b = Id(w % keys, 1);
            var data = new byte[16384];
            data[0] = (byte)w;
            await start.Task;
            for (int i = 0; i < n; i++)
            {
                data[^1] = (byte)i;
                var t = Stopwatch.GetTimestamp();
                try
                {
                    switch ((i + w / keys) % 4)
                    {
                        case 0: await store.SaveAsync(data, a); break;
                        case 1: store.Move(a, b); break;
                        case 2: store.Save(data, a); break;
                        default: store.Delete(b); break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (Interlocked.Increment(ref errors) <= 2) Console.Error.WriteLine(ex.Message);
                }
                times[w*n+i] = (Stopwatch.GetTimestamp()-t) * 1000.0 / Stopwatch.Frequency;
            }
        }).ToArray();
        var timer = Stopwatch.StartNew();
        start.SetResult(true);
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(90));
        timer.Stop();
        Array.Sort(times);
        var disk = Enumerable.Range(0, keys).SelectMany(k => new[] {Id(k,0), Id(k,1)})
            .Where(id => File.Exists(store.GetFullFileName(id))).ToHashSet();
        bool mismatch = store.GetCount() != disk.Count || !disk.SetEquals(store.GetIds(0, 10000));
        int temps = Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Count();
        Console.WriteLine($"{parallel},{keys},{times.Length},{errors},{(times.Length-errors)/timer.Elapsed.TotalSeconds:F0},{times[(int)(times.Length*.95)]:F2},{mismatch},{temps}");
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
