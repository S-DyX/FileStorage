using FileStorage.Core.Contracts;
using FileStorage.Core.Interfaces;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using FileStorage.Contracts;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using FileStorage.Core;
using Service.Registry.Common.Entities;

static class Load
{
    internal static async Task Run(WebApplication app, FileStorageSettings settings, FileStorageFactory factory,
        FolderStorageFactory folders, Logger logger, FileStorageRestService files, FolderStorageRestService dirs,
        Stats stats, string root, int seconds, bool arrays)
    {
        Directory.CreateDirectory(root);
        using var registry = new TcpClientRegistry(logger);
        var processor = new MessageProcessingService(registry, folders, app.Services.GetRequiredService<IFolderStorageService>(),
            logger, factory, app.Services.GetRequiredService<IFileStorageService>());
        using var server = new TcpCommandServer(settings, registry, processor, logger);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", flags).GetValue(server);
        var connections = (HashSet<TcpClientContainer>)typeof(TcpClientRegistry).GetField("_commands", flags).GetValue(registry);
        var running = server.StartAsync();
        var endpoint = new TcpClientResponseSettings { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        using var process = Process.GetCurrentProcess();
        using var reads = new SemaphoreSlim(8);
        using var posts = new SemaphoreSlim(12);
        using var writes = new SemaphoreSlim(12);
        int fromHttp = 0, fromTcp = 0, errors = 0;
        long httpWrite = 0, tcpWrite = 0, httpRead = 0, tcpRead = 0;
        var clock = new Stopwatch();
        Console.WriteLine("phase,seconds,http_to_tcp,tcp_to_http,post,range,json,errors,connections,live_bytes,private_bytes,threads,handles,temp,binary,cpu_ms,http_write_ms,tcp_write_ms,http_read_ms,tcp_read_ms");
        long Milliseconds(long ticks) => (long)(1000d * ticks / Stopwatch.Frequency);
        void Sample(string phase)
        {
            long live = GC.GetTotalMemory(true);
            process.Refresh();
            int open;
            lock (connections) open = connections.Count;
            int temp = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count(f => f.EndsWith(".part") || f.EndsWith(".tmp"));
            Console.WriteLine($"{phase},{clock.ElapsedMilliseconds/1000},{fromHttp},{fromTcp},{stats.Post},{stats.Range},{stats.Json},{errors},{open},{live},{process.PrivateMemorySize64},{process.Threads.Count},{process.HandleCount},{temp},{stats.Binary},{(long)process.TotalProcessorTime.TotalMilliseconds},{Milliseconds(httpWrite)},{Milliseconds(tcpWrite)},{Milliseconds(httpRead)},{Milliseconds(tcpRead)}");
            if (phase != "end" && open != 1024) throw new Exception("Connection dropped");
            if (phase == "end" && (open + temp + errors + stats.Json != 0 || stats.Binary != fromHttp || stats.Post != fromHttp || stats.Range != fromTcp || fromHttp * (long)fromTcp == 0))
                throw new InvalidDataException("Mixed run failed");
        }
        var peers = new List<AsyncTcpStorageClient>();
        async Task Work(AsyncTcpStorageClient client, int i)
        {
            bool folder = (i & 2) != 0;
            string key = i.ToString("X40"), id = folder ? key.GetSha1Hash() : key;
            string group = folder ? "mixed".GetSha1Hash() : null, name = folder ? "dirs" : "docs";
            byte[] data = new byte[i % 32 < 4 ? 1048576 : 65536];
            new Random(i).NextBytes(data);
            for (int n = 0; clock.Elapsed.TotalSeconds < seconds && errors == 0; n++)
            {
                int offset = (int)((n * 17011L + i) % (data.Length - 16383));
                BitConverter.TryWriteBytes(data.AsSpan(offset), n);
                byte[] result;
                if (((n + i) & 1) == 0)
                {
                    await posts.WaitAsync();
                    long started = Stopwatch.GetTimestamp();
                    try
                    {
                        if (arrays)
                        {
                            if (folder) dirs.Write("mixed", key, name, data, null);
                            else files.SaveBytes(id, data, name, null);
                        }
                        else
                        {
                            using var stream = new MemoryStream(data);
                            if (folder) await dirs.WriteAsync("mixed", key, name, stream);
                            else await files.SaveBytesAsync(id, name, stream);
                        }
                    }
                    finally { Interlocked.Add(ref httpWrite, Stopwatch.GetTimestamp() - started); posts.Release(); }
                    started = Stopwatch.GetTimestamp();
                    result = await client.GetBytesAsync(id, offset, 16384, name, group);
                    Interlocked.Add(ref tcpRead, Stopwatch.GetTimestamp() - started);
                    Interlocked.Increment(ref fromHttp);
                }
                else
                {
                    await writes.WaitAsync();
                    long started = Stopwatch.GetTimestamp();
                    try { await client.SaveBytesAsync(id, data, name, group); }
                    finally { Interlocked.Add(ref tcpWrite, Stopwatch.GetTimestamp() - started); writes.Release(); }
                    await reads.WaitAsync();
                    started = Stopwatch.GetTimestamp();
                    try { result = folder ? dirs.Read("mixed", key, offset, 16384, name) : files.GetBytes(id, offset, 16384, name); }
                    finally { Interlocked.Add(ref httpRead, Stopwatch.GetTimestamp() - started); reads.Release(); }
                    Interlocked.Increment(ref fromTcp);
                }
                if (!data.AsSpan(offset, 16384).SequenceEqual(result)) throw new InvalidDataException($"Mismatch {i}/{n}");
            }
        }
        try
        {
            for (int i = 0; i < 1024; i++) peers.Add(await AsyncTcpStorageClient.ConnectAsync(endpoint, 1));
            Sample("start");
            clock.Start();
            var workers = Task.WhenAll(peers.Select(async (client, i) =>
            {
                await Task.Yield();
                try { await Work(client, i); }
                catch { Interlocked.Increment(ref errors); throw; }
            }));
            while (await Task.WhenAny(workers, Task.Delay(15000)) != workers) Sample("run");
            await workers;
            Sample("done");
        }
        finally
        {
            foreach (var client in peers) await client.DisposeAsync();
            server.Stop();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await Task.Delay(2000);
        Sample("end");
    }
}
