using FileStorage.Core;
using System.Diagnostics;

static class Bulk
{
    internal static async Task Run(int workers, int iterations)
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using var profile = new Profile();
            var settings = new FileStorageSettings(root);
            settings.Compression.Enabled = false;
            using var store = new FileStorage.Core.FileStorage("bulk", settings, new FileStorageVirtual(), new Logger());
            var ids = Enumerable.Range(1, workers).Select(i => i.ToString("x40")).ToArray();
            var data = ids.Select(_ => new byte[2 * 1048576 + 17]).ToArray();
            foreach (var id in ids) await store.SaveAsync(data[0], id);
            var before = Profile.Values().Split(',').Select(long.Parse).ToArray();
            using var p = Process.GetCurrentProcess();
            var cpu = p.TotalProcessorTime;
            var kernel = p.PrivilegedProcessorTime;
            var sw = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, workers).Select(async i =>
            {
                await Task.Yield();
                for (int n = 1; n <= iterations; n++)
                {
                    BitConverter.TryWriteBytes(data[i].AsSpan(), n);
                    using var input = new MemoryStream(data[i], false);
                    await store.SaveAsync(input, ids[i]);
                }
            }));
            sw.Stop();
            var elapsedKernel = p.PrivilegedProcessorTime - kernel;
            var elapsedCpu = p.TotalProcessorTime - cpu;
            var values = Profile.Values().Split(',').Select(long.Parse).Zip(before,(a,b)=>a-b).ToArray();
            var metrics = Profile.Header.Split(',').Zip(values).ToDictionary(v=>v.First,v=>v.Second);
            int count = iterations * workers;
            foreach (var key in new[] {"file_move_count","index_update_count","journal_write_count"})
                if (metrics[key] != count) throw new InvalidDataException(key);
            for (int i = 0; i < workers; i++)
                if (!File.ReadAllBytes(store.GetFullFileName(ids[i])).AsSpan().SequenceEqual(data[i]))
                    throw new InvalidDataException(ids[i]);
            if (Directory.EnumerateFiles(root,"*.tmp",SearchOption.AllDirectories).Any())
                throw new InvalidDataException("Temporary file");
            Console.WriteLine($"{typeof(FileStorageVirtual).Assembly.GetName().Version},{workers},{count},{sw.ElapsedMilliseconds},{(long)elapsedKernel.TotalMilliseconds},{(long)elapsedCpu.TotalMilliseconds},{metrics["file_move_us"]},{metrics["handle_moves"]},{metrics["rename_retries"]}");
        }
        finally { Directory.Delete(root,true); }
    }
}