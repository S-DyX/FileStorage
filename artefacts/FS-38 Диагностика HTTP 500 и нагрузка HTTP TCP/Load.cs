using FileStorage.Core.Contracts;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using FileStorage.Contracts;
using FileStorage.Core;
using System.Diagnostics;
using Service.Registry.Common.Entities;

static class Load
{
    internal static async Task Run(Probe probe, int seconds, int clients, int postLimit, bool alternate)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { typeof(Load).Assembly.Location, "--server" }
        };
        if (alternate) startInfo.ArgumentList.Add("--alternate");
        using var server = Process.Start(startInfo);
        try { await Workload(server, probe, seconds, clients, postLimit, alternate); }
        finally
        {
            server.StandardInput.Close();
            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (server.ExitCode != 0) throw new Exception($"Server exited with {server.ExitCode}");
        }
    }

    static async Task Workload(Process server, Probe probe, int seconds, int clients, int postLimit, bool alternate)
    {
        bool multipart = Environment.GetEnvironmentVariable("FS38_MULTIPART") == "1";
        int extraBlocks = 0;
        var addresses = (await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))).Split(' ');
        var http = new RestClientResponseSettings { Host = addresses[0] };
        var files = new FileStorageRestService(http);
        var dirs = new FolderStorageRestService(http);
        var endpoint = new TcpClientResponseSettings { Address = "127.0.0.1", Port = int.Parse(addresses[1]) };
        using var reads = new SemaphoreSlim(8);
        using var posts = new SemaphoreSlim(postLimit);
        using var writes = new SemaphoreSlim(12);
        int fromHttp = 0, fromTcp = 0, errors = 0;
        long httpWrite = 0, tcpWrite = 0, httpRead = 0, tcpRead = 0;
        long largeTime = 0; int largeCount = 0;
        var clock = new Stopwatch();
        Console.WriteLine($"phase,ms,http_to_tcp,tcp_to_http,errors,http_write_ms,tcp_write_ms,http_read_ms,tcp_read_ms,large_http_count,large_http_ms,{Probe.Header("client")},connections,temp,post,binary,range,json,post_server_ms,{Probe.Header("server")},idle,total,probe_count,write_us,read_file_us,move_us,snapshots,server_errors");
        long Milliseconds(long ticks) => (long)(1000d * ticks / Stopwatch.Frequency);
        async Task Sample(string phase)
        {
            await server.StandardInput.WriteLineAsync(phase);
            string state = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
                ?? throw new EndOfStreamException();
            Console.WriteLine($"{phase},{clock.ElapsedMilliseconds},{fromHttp},{fromTcp},{errors},{Milliseconds(httpWrite)},{Milliseconds(tcpWrite)},{Milliseconds(httpRead)},{Milliseconds(tcpRead)},{largeCount},{Milliseconds(largeTime)},{probe.Sample()},{state}");
            var fields = state.Split(',');
            if (int.Parse(fields[0]) != (phase is "end" or "cool" ? 0 : clients)) throw new Exception("Connection count mismatch");
            if (phase == "cool" && (int.Parse(fields[^1]) + int.Parse(fields[1]) + errors + int.Parse(fields[5]) != 0 ||
                int.Parse(fields[2]) != fromHttp + extraBlocks || int.Parse(fields[3]) != fromHttp + extraBlocks ||
                int.Parse(fields[4]) != fromTcp || fromHttp * (long)fromTcp == 0))
                throw new InvalidDataException("Mixed run failed");
        }
        var peers = new List<AsyncTcpStorageClient>();
        async Task Work(AsyncTcpStorageClient client, int i)
        {
            bool folder = (i & 2) != 0;
            string key = i.ToString("X40"), id = folder ? key.GetSha1Hash() : key;
            string group = folder ? "mixed".GetSha1Hash() : null, name = folder ? "dirs" : "docs";
            byte[] data = new byte[multipart || i % 32 == 0 ? 2 * 1048576 + 17 : 65536];
            new Random(i).NextBytes(data);
            for (int n = 0; clock.Elapsed.TotalSeconds < seconds && errors < 50; n++)
            {
                int offset = (int)((n * 17011L + i) % (data.Length - 16383));
                // During odd minutes retain the last payload but read at changing offsets.
                if (!alternate || clock.ElapsedMilliseconds / 60000 % 2 == 0)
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
                    catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.BadRequest)
                    {
                        Console.Error.WriteLine($"HTTP 400 at {clock.ElapsedMilliseconds}ms worker={i} iteration={n}");
                        Interlocked.Increment(ref errors);
                        await Task.Delay(2000);
                        continue;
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
                    result = await client.GetBytesAsync(id, offset, 16384, name, group);
                    Interlocked.Add(ref tcpRead, Stopwatch.GetTimestamp() - started);
                    if(data.Length>65536) Interlocked.Add(ref extraBlocks,2);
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
                    try { result = folder ? dirs.Read("mixed", key, offset, 16384, name) : files.GetBytes(id, offset, 16384, name); }
                    finally { Interlocked.Add(ref httpRead, Stopwatch.GetTimestamp() - started); reads.Release(); }
                    Interlocked.Increment(ref fromTcp);
                }
                if (!data.AsSpan(offset, 16384).SequenceEqual(result)) throw new InvalidDataException($"Mismatch {i}/{n}");
                await Task.Delay(multipart ? 180 : 2000);
            }
        }
        try
        {
            for (int i = 0; i < clients; i++) peers.Add(await AsyncTcpStorageClient.ConnectAsync(endpoint, 1));
            await Sample("start");
            clock.Start();
            var workers = Task.WhenAll(peers.Select(async (client, i) =>
            {
                await Task.Delay(i*3);
                try { await Work(client, i); }
                catch { Interlocked.Increment(ref errors); throw; }
            }));
            using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            long next = 15000;
            while (!workers.IsCompleted && await ticks.WaitForNextTickAsync())
            {
                if (clock.ElapsedMilliseconds >= next)
                {
                    await Sample("run");
                    next += 15000;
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
        await Sample("end");
        await Task.Delay(15000);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        await Sample("cool");
    }
}

