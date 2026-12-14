using FileStorage.Core;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Globalization;
using Storage = FileStorage.Core.FileStorage;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string root = Path.Combine(Path.GetTempPath(), "repeat-" + Guid.NewGuid().ToString("N"));
try
{
    var settings = new FileStorageSettings(root);
    settings.Compression.Enabled = false;
    using var storage = new Storage("docs", settings, new FileStorageVirtual(), null);
    string id = new string('a', 40);
    Console.WriteLine("size,method,change,iterations,ms_per_op,write_bytes_per_op");
    foreach (int size in new[] { 4096, 4194304 })
    foreach (string method in new[] { "array", "stream", "arrayAsync", "streamAsync" })
    foreach (string change in new[] { "same", "last", "middle" })
    {
        var bytes = new byte[size];
        new Random(31).NextBytes(bytes);
        async Task Save()
        {
            if (change == "last") bytes[^1] ^= 1;
            if (change == "middle") bytes[size / 2] ^= 1;
            switch (method)
            {
                case "array": storage.Save(bytes, id); break;
                case "arrayAsync": await storage.SaveAsync(bytes, id); break;
                case "stream": storage.SaveStream(new MemoryStream(bytes, false), id); break;
                default: await storage.SaveStreamAsync(new MemoryStream(bytes, false), id); break;
            }
        }
        for (int i = 0; i < 5; i++) await Save();
        int n = size > 4096 ? 24 : 160;
        var before = Written();
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) await Save();
        watch.Stop();
        var wrote = Written() - before;
        if (!File.ReadAllBytes(storage.GetFullFileName(id)).AsSpan().SequenceEqual(bytes)) throw new IOException();
        Console.WriteLine($"{size},{method},{change},{n},{watch.Elapsed.TotalMilliseconds/n:F4},{wrote/(ulong)n}");
    }
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

static ulong Written()
{
    var counters = new ulong[6];
    if (!GetProcessIoCounters(new IntPtr(-1), counters)) throw new IOException();
    return counters[4];
}
[DllImport("kernel32.dll")]
static extern bool GetProcessIoCounters(IntPtr process, [Out] ulong[] counters);
