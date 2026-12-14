using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using FileStorage.Core;
using Service.Registry.Common.Entities;

static class MemoryProbe
{
    internal static async Task Serve(FileStorageSettings settings, FileStorageFactory factory, FolderStorageFactory folders, Logger logger)
    {
        using var registry = new TcpClientRegistry(logger);
        var processor = new MessageProcessingService(registry, folders,
            new FolderStorageService(folders, null, settings, logger), logger,
            factory, new FileStorageService(factory, null, settings, logger));
        using var server = new TcpCommandServer(settings, registry, processor, logger);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", flags).GetValue(server);
        var clients = (HashSet<TcpClientContainer>)typeof(TcpClientRegistry).GetField("_commands", flags).GetValue(registry);
        var running = server.StartAsync();
        Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port);
        using var proc = Process.GetCurrentProcess();
        while (int.TryParse(Console.ReadLine(), out int expected))
        {
            if (expected < 0)
            {
                lock (clients)
                {
                    foreach (var item in clients)
                    {
                        item.Client.ReceiveBufferSize = -expected * 1024;
                        if (item.Client.ReceiveBufferSize != -expected * 1024) throw new IOException("Buffer not set");
                    }
                }
                Console.WriteLine("ok");
                continue;
            }
            if (!SpinWait.SpinUntil(() => { lock (clients) return clients.Count == expected; }, 15000))
                throw new TimeoutException();
            await Task.Delay(350);
            long live = GC.GetTotalMemory(true);
            proc.Refresh();
            lock (clients)
                Console.WriteLine($"{clients.Count},{live},{proc.PrivateMemorySize64},{proc.HandleCount},{proc.Threads.Count},{clients.FirstOrDefault()?.Client.ReceiveBufferSize ?? 0}");
        }
        server.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task CompareBuffers(Process server, List<AsyncTcpStorageClient> clients, TcpClientResponseSettings endpoint)
    {
        const int count = 512;
        for (int i = 0; i < count; i++) clients.Add(await AsyncTcpStorageClient.ConnectAsync(endpoint, 1));
        await server.StandardInput.WriteLineAsync(count.ToString());
        await server.StandardOutput.ReadLineAsync();
        Console.WriteLine("size,receive_kib,round,operations,ms");
        foreach (int size in new[] { 65536, 262144 })
        {
            var data = new byte[size];
            new Random(20).NextBytes(data);
            async Task Transfer()
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = 12 },
                    async (i, ct) =>
                    {
                        string id = i.ToString("X40");
                        await clients[i].SaveBytesAsync(id, data, "docs");
                        var read = await clients[i].GetBytesAsync(id, 0, 16384, "docs");
                        if (!data.AsSpan(0, 16384).SequenceEqual(read)) throw new InvalidDataException();
                    });
            }
            await Transfer();
            int[] buffers = { 64, 128, 384 };
            for (int round = 0; round < buffers.Length; round++)
            for (int j = 0; j < buffers.Length; j++)
            {
                int kib = buffers[(round + j) % buffers.Length];
                await server.StandardInput.WriteLineAsync((-kib).ToString());
                if (await server.StandardOutput.ReadLineAsync() != "ok") throw new IOException("Buffer switch failed");
                var watch = Stopwatch.StartNew();
                for (int repeat = 0; repeat < 3; repeat++) await Transfer();
                Console.WriteLine($"{size},{kib},{round},{count * 3},{watch.ElapsedMilliseconds}");
            }
        }
    }

    internal static async Task Run(bool compare)
    {
        using var server = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(MemoryProbe).Assembly.Location, "--server" },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        });
        var clients = new List<AsyncTcpStorageClient>();
        var timer = new Stopwatch();
        try
        {
            var endpoint = new TcpClientResponseSettings { Address = "127.0.0.1", Port = int.Parse(await server.StandardOutput.ReadLineAsync()) };
            if (compare)
            {
                await CompareBuffers(server, clients, endpoint);
                return;
            }
            Console.WriteLine("phase,connections,server_live,server_private,handles,threads,receive_buffer,client_live,ms");
            async Task Sample(string phase)
            {
                await server.StandardInput.WriteLineAsync(clients.Count.ToString());
                var row = await server.StandardOutput.ReadLineAsync();
                if (row == null || !row.StartsWith(clients.Count + ",")) throw new InvalidDataException();
                Console.WriteLine($"{phase},{row},{GC.GetTotalMemory(true)},{timer.ElapsedMilliseconds}");
            }
            foreach (int count in new[] { 128, 1024, 2048 })
            {
                while (clients.Count < count) clients.Add(await AsyncTcpStorageClient.ConnectAsync(endpoint, 1));
                await Sample("idle");
            }
            var data = new byte[65536];
            new Random(20).NextBytes(data);
            timer.Start();
            await Parallel.ForEachAsync(Enumerable.Range(0, clients.Count), new ParallelOptions { MaxDegreeOfParallelism = 12 },
                async (i, ct) =>
                {
                    var id = i.ToString("X40");
                    await clients[i].SaveBytesAsync(id, data, "docs");
                    var actual = await clients[i].GetBytesAsync(id, 0, data.Length, "docs");
                    if (!data.AsSpan().SequenceEqual(actual)) throw new InvalidDataException();
                });
            timer.Stop();
            await Sample("used");
            foreach (var client in clients) await client.DisposeAsync();
            clients.Clear();
            await Sample("closed");
        }
        finally
        {
            foreach (var client in clients) await client.DisposeAsync();
            server.StandardInput.Close();
            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (server.ExitCode != 0) throw new Exception("Probe server failed");
        }
    }
}
