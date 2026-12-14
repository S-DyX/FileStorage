using System.Diagnostics;

// No server, clients, index, session registry or application journal.
static class DiskOnly
{
    internal static async Task Run()
    {
        const int workers = 8, batch = 64, rounds = 36;
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var buffers = Enumerable.Range(0, workers).Select(i =>
            {
                var buffer = new byte[2 * 1048576];
                new Random(26 + i).NextBytes(buffer);
                return buffer;
            }).ToArray();
            Console.WriteLine("gib,seconds,files_s,flush_us,gen2");
            var wall = Stopwatch.StartNew();
            for (int round = 1; round <= rounds; round++)
            {
                long start = Stopwatch.GetTimestamp(), ticks = 0;
                await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Task.Run(() =>
                {
                    string path = Path.Combine(root, i.ToString());
                    var bytes = buffers[i];
                    long local = 0;
                    for (int n = 0; n < batch; n++)
                    {
                        BitConverter.TryWriteBytes(bytes.AsSpan(), round * batch + n);
                        using (var stream = new FileStream(path + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
                        {
                            stream.Write(bytes);
                            long t = Stopwatch.GetTimestamp();
                            stream.Flush(true);
                            local += Stopwatch.GetTimestamp() - t;
                        }
                        File.Move(path + ".tmp", path, true);
                    }
                    Interlocked.Add(ref ticks, local);
                })));
                double secs = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
                Console.WriteLine(FormattableString.Invariant($"{round},{wall.Elapsed.TotalSeconds:F3},{workers*batch/secs:F1},{ticks*1e6/Stopwatch.Frequency/(workers*batch):F1},{GC.CollectionCount(2)}"));
            }
            for (int i = 0; i < workers; i++)
                if (!File.ReadAllBytes(Path.Combine(root, i.ToString())).AsSpan().SequenceEqual(buffers[i]))
                    throw new InvalidDataException();
        }
        finally { Directory.Delete(root, true); }
    }
}
