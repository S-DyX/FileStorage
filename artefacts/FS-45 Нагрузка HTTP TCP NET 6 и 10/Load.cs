using System.Security.Cryptography;
using FileStorage.Core.Contracts;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using FileStorage.Contracts;
using FileStorage.Core;
using System.Diagnostics;
using Service.Registry.Common.Entities;

static class Load
{
    internal static async Task Run(Probe probe, int seconds, int[] sizes)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "exec", "--runtimeconfig",
                Path.Combine(AppContext.BaseDirectory, "FileStorage.Api.Host.runtimeconfig.json"),
                typeof(Load).Assembly.Location, "--server" }
        };
        using var server = Process.Start(startInfo);
        try { await Workload(server, probe, seconds, sizes); }
        finally
        {
            server.StandardInput.Close();
            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (server.ExitCode != 0) throw new Exception($"Server exited with {server.ExitCode}");
        }
    }

    static async Task Workload(Process server, Probe probe, int seconds, int[] sizes)
    {
        int clients = 0, cycle = 0;
        int extraBlocks = 0, extraRanges = 0, verified = 0;
        long written = 0, checkedBytes = 0;
        var addresses = (await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))).Split(' ');
        var http = new RestClientResponseSettings { Host = addresses[0] };
        var files = new FileStorageRestService(http);
        var dirs = new FolderStorageRestService(http);
        var endpoint = new TcpClientResponseSettings { Address = "127.0.0.1", Port = int.Parse(addresses[1]) };
        using var reads = new SemaphoreSlim(8);
        using var posts = new SemaphoreSlim(8);
        using var writes = new SemaphoreSlim(12);
        int fromHttp = 0, fromTcp = 0, errors = 0;
        long httpWrite = 0, tcpWrite = 0, httpRead = 0, tcpRead = 0;
        long largeTime = 0; int largeCount = 0;
        var clock = new Stopwatch();
        Console.WriteLine($"cycle,target,phase,ms,http_to_tcp,tcp_to_http,errors,http_write_ms,tcp_write_ms,http_read_ms,tcp_read_ms,large_http_count,large_http_ms,{Probe.Header("client")},connections,temp,post,binary,range,json,post_server_ms,{Probe.Header("server")},{Handles.Header("server")},{Handles.Header("client")},snapshots,server_errors,post_extra,range_extra,verified,written,checked_bytes");
        long Milliseconds(long ticks) => (long)(1000d * ticks / Stopwatch.Frequency);
        async Task Sample(string phase)
        {
            await server.StandardInput.WriteLineAsync(phase);
            string state = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
                ?? throw new EndOfStreamException();
            var fields = state.Split(',');
            var metrics = string.Join(",", fields, 0, fields.Length - 2);
            Console.WriteLine($"{cycle},{clients},{phase},{clock.ElapsedMilliseconds},{fromHttp},{fromTcp},{errors}," +
                $"{Milliseconds(httpWrite)},{Milliseconds(tcpWrite)},{Milliseconds(httpRead)},{Milliseconds(tcpRead)},{largeCount},{Milliseconds(largeTime)}," +
                $"{probe.Sample()},{metrics},{Handles.Capture()},{fields[^2]},{fields[^1]},{extraBlocks},{extraRanges},{verified},{written},{checkedBytes}");
            if (int.Parse(fields[0]) != (phase is "base" or "drain" or "idle" or "rest" ? 0 : clients)) throw new Exception("Connection count mismatch");
            if ((phase is "drain" or "idle" or "rest") && (int.Parse(fields[^1]) + int.Parse(fields[1]) + errors + int.Parse(fields[5]) != 0 ||
                int.Parse(fields[2]) != fromHttp + extraBlocks || int.Parse(fields[3]) != fromHttp + extraBlocks ||
                int.Parse(fields[4]) != fromTcp + extraRanges || fromHttp * (long)fromTcp == 0))
                throw new InvalidDataException("Mixed run failed");
        }
        var peers = new List<AsyncTcpStorageClient>();
        async Task Work(AsyncTcpStorageClient client, int i)
        {
            bool folder = (i & 2) != 0;
            string key = i.ToString("X40"), id = folder ? key.GetSha1Hash() : key;
            string group = folder ? "mixed".GetSha1Hash() : null, name = folder ? "dirs" : "docs";
            byte[] data = new byte[i == 0 ? 64 * 1048576 : i % 32 == 0 ? 2 * 1048576 + 17 : i % 16 == 1 ? 4096 : 65536];
            new Random(i).NextBytes(data);
            for (int n = 0; clock.Elapsed.TotalSeconds < seconds && errors == 0; n++)
            {
                if (i == 0 && n == 2) Array.Resize(ref data, 65536);
                bool full = n < 2 && i is 0 or 1 or 2 or 32;
                int count = Math.Min(data.Length, full ? 1048576 : 16384);
                int offset = full ? 0 : (int)((n * 17011L + i) % (data.Length - count + 1));
                BitConverter.TryWriteBytes(data.AsSpan(offset), n);
                byte[] result;
                if (((n + i) & 1) == 0)
                {
                    await posts.WaitAsync();
                    long started = Stopwatch.GetTimestamp();
                    try
                    {
                        using var input = new MemoryStream(data, false);
                        if (folder) await dirs.WriteAsync("mixed", key, name, input);
                        else await files.SaveBytesAsync(id, name, input);
                    }
                    finally
                    {
                        long duration = Stopwatch.GetTimestamp() - started;
                        Interlocked.Add(ref httpWrite, duration);
                        if (data.Length > 65536)
                        {
                            Interlocked.Add(ref largeTime, duration);
                            Interlocked.Increment(ref largeCount);
                        }
                        posts.Release();
                    }
                    started = Stopwatch.GetTimestamp();
                    result = await client.GetBytesAsync(id, offset, count, name, group);
                    Interlocked.Add(ref tcpRead, Stopwatch.GetTimestamp() - started);
                    if(data.Length>65536) Interlocked.Add(ref extraBlocks,(data.Length-1)/1048576);
                    Interlocked.Increment(ref fromHttp);
                }
                else
                {
                    await writes.WaitAsync();
                    long started = Stopwatch.GetTimestamp();
                    try { using var input = new MemoryStream(data, false); await client.SaveBytesAsync(id, input, name, group); }
                    finally { Interlocked.Add(ref tcpWrite, Stopwatch.GetTimestamp() - started); writes.Release(); }
                    await reads.WaitAsync();
                    started = Stopwatch.GetTimestamp();
                    try { result = folder ? dirs.Read("mixed", key, offset, count, name) : files.GetBytes(id, offset, count, name); }
                    finally { Interlocked.Add(ref httpRead, Stopwatch.GetTimestamp() - started); reads.Release(); }
                    Interlocked.Increment(ref fromTcp);
                }
                if (full)
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    hash.AppendData(result);
                    for (int pos = count; pos < data.Length; pos += count)
                    {
                        int length = Math.Min(count, data.Length-pos);
                        byte[] next;
                        if (((n+i)&1)==0) next = await client.GetBytesAsync(id,pos,length,name,group);
                        else
                        {
                            next = folder ? dirs.Read("mixed",key,pos,length,name) : files.GetBytes(id,pos,length,name);
                            Interlocked.Increment(ref extraRanges);
                        }
                        hash.AppendData(next);
                    }
                    if (!SHA256.HashData(data).AsSpan().SequenceEqual(hash.GetHashAndReset())) throw new InvalidDataException("SHA256 mismatch");
                    Interlocked.Increment(ref verified);
                    Console.Error.WriteLine($"verified cycle={cycle} i={i} n={n} bytes={data.Length}");
                }
                Interlocked.Add(ref written,data.Length);
                Interlocked.Add(ref checkedBytes,full ? data.Length : count);
                if (!data.AsSpan(offset, count).SequenceEqual(result)) throw new InvalidDataException($"Mismatch {i}/{n}");
                await Task.Delay(2000);
            }
        }
        await Sample("base");
        foreach (var size in sizes)
        {
            cycle++;
            clients = size;
            peers.Clear();
            clock.Reset();
            if (server.HasExited) throw new InvalidOperationException("Server stopped");
            try
            {
                for (int i = 0; i < clients; i++) peers.Add(await AsyncTcpStorageClient.ConnectAsync(endpoint, 1));
                await Sample("start");
                clock.Start();
                var workers = Task.WhenAll(peers.Select(async (client, i) =>
                {
                    await Task.Delay(i*1500/clients);
                    try { await Work(client, i); }
                    catch { Interlocked.Increment(ref errors); throw; }
                }));
                using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
                long next = 5000;
                while (!workers.IsCompleted && await ticks.WaitForNextTickAsync())
                {
                    if (clock.ElapsedMilliseconds >= next)
                    {
                        await Sample("run");
                        next += 20000;
                    }
                }
                await workers;
                await Sample("done");
            }
            finally
            {
                foreach (var client in peers) await client.DisposeAsync();
            }
            await Task.Delay(2000);
            await Sample("drain");
            await Task.Delay(18000);
            await Sample("idle");

        }
        peers.Clear();
        await Task.Delay(60000);
        await Sample("rest");
    }
}
