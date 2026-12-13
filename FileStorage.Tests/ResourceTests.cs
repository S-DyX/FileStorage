using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using FileStorage.Core.Interfaces;
using Client = FileStorage.Contracts.Rest.Impl.FileStorage.CommandTcpSocketClient;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public ResourceTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task IdleClientsProcessFragmentedAndPipelinedCommandsInOrderAndDrainOnStop()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Connection.Tcp.Port = 0;
        var logger = new Logger();
        using var factory = new FileStorageFactory(settings, new FileStorageVirtual(), logger);
        var files = new FileStorageService(factory, null, settings, logger);
        using var registry = new TcpClientRegistry(logger);
        var service = new MessageProcessingService(registry, null, null, logger, factory, files);
        using var server = new TcpCommandServer(settings, registry, service, logger);
        var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", Private).GetValue(server);
        var running = Task.Run(server.Start);
        var clients = new List<TcpClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        byte[] Frame(string id, TcpMessageType type, ReadMessage read = null) =>
            JsonSerializer.SerializeToUtf8Bytes(new TcpCommonMessage { RequestId = id, Type = type, ReadCommand = read }).AddHeader();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => listener.Server.IsBound, 3000));
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var process = Process.GetCurrentProcess();
            int before = process.Threads.Count;
            var open = Frame("open", TcpMessageType.OpenConnection);
            var exists = Frame("exists", TcpMessageType.IsExists, new ReadMessage { FileId = new string('a', 40) });
            var invalid = Frame("missing", TcpMessageType.Read);
            for (int i = 0; i < 128; i++)
            {
                var client = new TcpClient();
                clients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                var stream = client.GetStream();
                await stream.WriteAsync(open.Concat(exists.Take(3)).ToArray(), token);
                var reader = new TcpFrameReader();
                var replies = new List<TcpCommonMessage>();
                var buffer = new byte[1024];
                bool sent = false;
                while (replies.Count < 3)
                {
                    int count = await stream.ReadAsync(buffer, token);
                    Assert.True(count > 0);
                    foreach (var json in reader.Append(buffer, count))
                        replies.Add(JsonSerializer.Deserialize<TcpCommonMessage>(json));
                    if (!sent && replies.Count > 0)
                    {
                        Assert.Equal("open", replies[0].RequestId);
                        Assert.Equal(TcpMessageType.Ok, replies[0].Type);
                        await stream.WriteAsync(exists.Skip(3).Concat(invalid).ToArray(), token);
                        sent = true;
                    }
                }
                Assert.Equal("exists", replies[1].RequestId);
                Assert.Equal(TcpMessageType.IsExists, replies[1].Type);
                Assert.False(replies[1].ReadCommand.IsExists);
                Assert.Equal("missing", replies[2].RequestId);
                Assert.Equal(TcpMessageType.BadRequest, replies[2].Type);
            }
            process.Refresh();
            int after = process.Threads.Count;
            _output.WriteLine($"128 clients, OS threads before {before}, after {after}");
            Assert.True(after - before < clients.Count / 2);

            // Первый клиент перестаёт читать после заголовка большого ответа.
            string id = new string('b', 40);
            var data = new byte[4 * 1024 * 1024];
            new Random(42).NextBytes(data);
            using (var input = new MemoryStream(data))
                files.SaveStream(input, id, null);
            clients[0].ReceiveBufferSize = 4096;
            var slow = clients[0].GetStream();
            await slow.WriteAsync(Frame("large", TcpMessageType.Read, new ReadMessage { FileId = id }), token);
            var header = new byte[5];
            for (int offset = 0; offset < header.Length;)
            {
                int count = await slow.ReadAsync(header.AsMemory(offset), token);
                Assert.True(count > 0);
                offset += count;
            }
            Assert.Equal((byte)'@', header[0]);
            Assert.True(BitConverter.ToInt32(header, 1) > data.Length);

            // Другой клиент в это время получает точный диапазон того же файла.
            var fast = clients[1].GetStream();
            await fast.WriteAsync(Frame("range", TcpMessageType.Read,
                new ReadMessage { FileId = id, Offset = 123, Length = 32768 }), token);
            var chunks = new TcpFrameReader();
            var chunk = new byte[4096];
            var responses = new List<string>();
            while (responses.Count == 0)
            {
                int count = await fast.ReadAsync(chunk, token);
                Assert.True(count > 0);
                responses.AddRange(chunks.Append(chunk, count));
            }
            var result = JsonSerializer.Deserialize<TcpCommonMessage>(Assert.Single(responses));
            Assert.Equal("range", result.RequestId);
            Assert.True(result.ReadCommand.IsPartial);
            Assert.Equal(data[123..(123 + 32768)], result.ReadCommand.Content);
            server.Stop();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var client in clients.Skip(1))
                Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], token));
        }
        finally
        {
            foreach (var client in clients)
                client.Dispose();
            server.Stop();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            factory.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public void OneTimerFlushesAllLogsAndStopsAfterLastDispose()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var scheduler = typeof(FileStorageLog).Assembly.GetType("FileStorage.Core.Interfaces.LogMaintenance");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var field = scheduler.GetField("_timer", flags);
        var logs = new List<FileStorageLog>();
        try
        {
            var before = Timer.ActiveCount;
            for (int i = 0; i < 200; i++)
                logs.Add(new FileStorageLog(Path.Combine(root, i.ToString())));
            _output.WriteLine($"200 journals, timers before {before}, after {Timer.ActiveCount}");
            var timer = Assert.IsType<Timer>(field.GetValue(null));
            logs[0].Write(EventType.FileSave, "first", 1, null);
            logs[^1].Write(EventType.FileSave, "last", 1, null);
            scheduler.GetMethod("Tick", flags).Invoke(null, new object[] { null });
            Assert.Equal(2, Directory.GetFiles(root, "*.log", SearchOption.AllDirectories).Length);
            foreach (var log in logs.Skip(1))
                log.Dispose();
            Assert.Same(timer, field.GetValue(null));
            logs[0].Dispose();
            Assert.Null(field.GetValue(null));
        }
        finally
        {
            foreach (var log in logs)
                log.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public void FailedConnectReleasesSocketAndDoesNotStartPing()
    {
        using var client = new Client(-1);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.Connect("127.0.0.1"));
        Assert.Null(typeof(Client).GetField("_clientSocket", Private).GetValue(client));
        Assert.Null(typeof(Client).GetField("_ping", Private).GetValue(client));
    }

    [Fact]
    public async Task PeerClosingDuringHandshakeReleasesSocket()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new Client(((IPEndPoint)listener.LocalEndpoint).Port);
            var connection = Task.Run(() => client.Connect("127.0.0.1"));
            using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
            peer.Client.Shutdown(SocketShutdown.Send);
            await Assert.ThrowsAsync<EndOfStreamException>(() => connection.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Null(typeof(Client).GetField("_clientSocket", Private).GetValue(client));
            Assert.Null(typeof(Client).GetField("_ping", Private).GetValue(client));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SilentPeerDoesNotBlockHandshakeAndIsDisconnectedOnTimeout()
    {
        var settings = new FileStorageSettings(Path.GetTempPath());
        settings.Connection.Tcp.Port = 0;
        using var registry = new TcpClientRegistry(null);
        var service = new MessageProcessingService(registry, null, null, new Logger(), null, null);
        using var server = new TcpCommandServer(settings, registry, service, null);
        var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", Private).GetValue(server);
        var running = Task.Run(server.Start);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => listener.Server.IsBound, 3000));
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var slow = new TcpClient();
            await slow.ConnectAsync(IPAddress.Loopback, port);
            await slow.GetStream().WriteAsync(new byte[] { (byte)'@', 5 });
            using var client = new Client(port);
            await Task.Run(() => client.Connect("127.0.0.1")).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.True(client.IsConnected);
            var ping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.EventSentMessage += _ => ping.TrySetResult(true);
            await ping.Task.WaitAsync(TimeSpan.FromSeconds(8));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Assert.Equal(0, await slow.GetStream().ReadAsync(new byte[1], timeout.Token));
            client.Stop();
            Assert.False(client.IsConnected);
            Assert.Null(typeof(Client).GetField("_ping", Private).GetValue(client));
            using var pending = new TcpClient();
            await pending.ConnectAsync(IPAddress.Loopback, port);
            await pending.GetStream().WriteAsync(new byte[] { (byte)'@' });
            server.Stop();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            server.Stop();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public void JournalHandlesPartialUtf8LongLinesAndTruncation()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var log = new FileStorageLog(root);
            var check = typeof(FileStorageLog).GetMethod("Check", Private);
            log.Write(EventType.FileSave, "local", 1, null);
            log.Flush();
            var path = Directory.GetFiles(root, "*.log", SearchOption.AllDirectories).Single();
            var first = log.GetLast();
            check.Invoke(log, null);
            Assert.Same(first, log.GetLast());
            string id = new string('я', 40000);
            var row = Encoding.UTF8.GetBytes($"{DateTime.UtcNow:O};{id};;1;42\r\n");
            using (var stream = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                stream.Write(row, 0, 65536);
                stream.Flush();
                check.Invoke(log, null);
                Assert.False(log.IsExists(id));
                stream.Write(row, 65536, row.Length - 65536);
            }
            check.Invoke(log, null);
            Assert.True(log.IsExists(id));
            log.Write(EventType.FileSave, "pending", 1, null);
            File.WriteAllText(path, $"{DateTime.UtcNow:O};replacement;;1;3\n");
            check.Invoke(log, null);
            Assert.False(log.IsExists(id));
            Assert.True(log.IsExists("replacement"));
            Assert.True(log.IsExists("pending"));
            log.Flush();
            using var reopened = new FileStorageLog(root);
            Assert.Equal(2, reopened.GetAll().Count);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private sealed class Logger : ILocalLogger
    {
        public bool IsDebugEnabled => false;
        public bool IsInfoEnabled => false;
        public bool IsWarnEnabled => false;
        public void Info(object message) { }
        public void Debug(object message) { }
        public void Error(string message, Exception ex) { }
        public void Error(string message) { }
        public void ErrorFormat(string format, params object[] args) { }
    }
}
