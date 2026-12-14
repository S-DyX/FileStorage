using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using Newtonsoft.Json;
using Xunit;
using Client = FileStorage.Contracts.Rest.Impl.FileStorage.CommandTcpSocketClient;
using ClientType = FileStorage.Contracts.Rest.Impl.FileStorage.TcpMessageType;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private sealed class TransferServer : IAsyncDisposable
    {
        private readonly Logger _logger = new();
        private readonly MessageProcessingService _processor;
        private readonly FolderStorageFactory _folders;
        private readonly TcpClientRegistry _registry;
        internal readonly string Root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        internal readonly FileStorageFactory Factory;
        internal readonly FileStorageService Files;

        internal TransferServer()
        {
            var settings = new FileStorageSettings(Root);
            Factory = new FileStorageFactory(settings, new FileStorageVirtual(), _logger);
            Files = new FileStorageService(Factory, null, settings, _logger);
            _folders = new FolderStorageFactory(settings, new FileStorageVirtual(), _logger);
            _registry = new TcpClientRegistry(_logger);
            _processor = new MessageProcessingService(_registry, _folders,
                new FolderStorageService(_folders, null, settings, _logger), _logger, Factory, Files);
        }

        internal Client Connect(out TcpClientContainer owner, string setting = null)
        {
            var client = ConnectedClient(out var peer);
            peer.SendBufferSize = 4096;
            var variable = "FILESTORAGE_" + setting;
            var old = Environment.GetEnvironmentVariable(variable);
            try
            {
                if (setting != null) Environment.SetEnvironmentVariable(variable, "1");
                owner = _registry.AddCommand(peer, peer.GetStream(), "", _processor);
            }
            finally
            {
                if (setting != null) Environment.SetEnvironmentVariable(variable, old);
            }
            return client;
        }

        internal async Task Stop()
        {
            _registry.Stop();
            var drain = (Task)typeof(TcpClientRegistry).GetProperty("Completion", Private).GetValue(_registry);
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async ValueTask DisposeAsync()
        {
            await Stop();
            _registry.Dispose();
            Factory.Dispose();
            _folders.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    private static SemaphoreSlim Gate(TcpClientContainer owner, string name)
    {
        var limits = typeof(TcpClientContainer).GetField("_limits", Private).GetValue(owner);
        return (SemaphoreSlim)limits.GetType().GetField(name, Private).GetValue(limits);
    }

    private static ClientType Block(Client client, string session, bool close = false, string folder = null, byte[] bytes = null)
    {
        var id = Guid.NewGuid().ToString();
        client.Send(JsonConvert.SerializeObject(new TcpCommonMessage
        {
            RequestId = id, Type = TcpMessageType.Write,
            WriteCommand = new WriteMessage
            {
                FileId = new string('a', 40), SessionId = session, FolderId = folder,
                StorageName = folder == null ? "docs" : "folders", Content = bytes ?? new byte[] { 1, 2 }, IsClose = close
            }
        }));
        return client.GetMessage(id).Type;
    }

    [Fact]
    public async Task DisconnectCleansOnlyOwnedPartsAndTtlKeepsActiveUploads()
    {
        await using var server = new TransferServer();
        using var first = server.Connect(out var owner);
        using var second = server.Connect(out _);
        string file = server.Files.GetFullName(new string('a', 40), "docs");
        Assert.Equal(ClientType.Write, Block(first, "one"));
        Assert.Equal(ClientType.Write, Block(first, "one", folder: new string('f', 40)));
        Assert.Equal(ClientType.Write, Block(second, "two"));
        Assert.Equal(ClientType.InternalServerError, Block(second, "one"));
        server.Factory.Get("docs").ClearTtl(DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(3, Directory.GetFiles(server.Root, "*.tmp", SearchOption.AllDirectories).Length);
        File.WriteAllBytes(file + "_old.tmp", new byte[] { 9 });
        Assert.Equal(ClientType.Write, Block(first, "old"));
        Assert.Equal(ClientType.Write, Block(first, "changed"));
        File.WriteAllBytes(file + "_changed.tmp", new byte[] { 8, 9 });
        File.SetLastWriteTimeUtc(file + "_changed.tmp", DateTime.UtcNow.AddDays(-1));
        first.Dispose();
        var completion = (Task)typeof(TcpClientContainer).GetProperty("Completion", Private).GetValue(owner);
        await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(file + "_one.tmp"));
        Assert.Empty(Directory.GetFiles(server.Root, "*_one.tmp", SearchOption.AllDirectories));
        Assert.True(File.Exists(file + "_old.tmp"));
        Assert.Equal(new byte[] { 8, 9 }, File.ReadAllBytes(file + "_changed.tmp"));
        Assert.True(File.Exists(file + "_two.tmp"));
        Assert.Equal(ClientType.Write, Block(second, "two", true));
        await server.Stop();
        Assert.Equal(new byte[] { 1, 2, 1, 2 }, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task PendingUploadsAreBoundedAndClosingOneReleasesCapacity()
    {
        await using var server = new TransferServer();
        using var client = server.Connect(out _);
        for (int i = 0; i < 32; i++)
            Assert.Equal(ClientType.Write, Block(client, i.ToString()));
        Assert.Equal(ClientType.InternalServerError, Block(client, "extra"));
        Assert.Equal(ClientType.Write, Block(client, "0", true));
        Assert.Equal(ClientType.Write, Block(client, "extra"));
        await server.Stop();
        Assert.Empty(Directory.GetFiles(server.Root, "*.tmp", SearchOption.AllDirectories));
        Assert.True(File.Exists(server.Files.GetFullName(new string('a', 40), "docs")));
    }

    private static SemaphoreSlim WriterSlots() =>
        (SemaphoreSlim)typeof(FileStorageFactory).Assembly.GetType("FileStorage.Core.Helpers.TcpUploads")
            .GetField("WriterSlots", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .GetValue(null);

    [Fact]
    public async Task ExplicitCancellationClosesWriterAndRejectsTrailingBlock()
    {
        await using var server = new TransferServer();
        using var client = server.Connect(out _);
        var id = new string('a', 40);
        var file = server.Files.GetFullName(id, "docs");
        Assert.Equal(ClientType.Write, Block(client, "cancel", bytes: new byte[65536]));
        Assert.Equal(15, WriterSlots().CurrentCount);
        server.Files.DeleteTemp(id, "docs");
        Assert.False(File.Exists(file + "_cancel.tmp"));
        Assert.Equal(16, WriterSlots().CurrentCount);
        Assert.Equal(ClientType.InternalServerError, Block(client, "cancel", true));
        Assert.False(File.Exists(file));
        Assert.Equal(ClientType.Write, Block(client, "new", true));
    }

    [Fact]
    public async Task LockedTcpDestinationReleasesWriterAndRollsBackPreExistingPrefix()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var server = new TransferServer();
        using var client = server.Connect(out _);
        Assert.Equal(ClientType.Write, Block(client, "original", true));
        var target = server.Files.GetFullName(new string('a', 40), "docs");
        var prefix = new byte[65536];
        new Random(25).NextBytes(prefix);
        File.WriteAllBytes(target + "_old.tmp", prefix);
        using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(ClientType.Write, Block(client, "owned", bytes: prefix));
            Assert.Equal(ClientType.InternalServerError, Block(client, "owned", true));
            Assert.Equal(16, WriterSlots().CurrentCount);
            Assert.False(File.Exists(target + "_owned.tmp"));
            Assert.Equal(ClientType.InternalServerError, Block(client, "old", true));
            Assert.True(prefix.SequenceEqual(File.ReadAllBytes(target + "_old.tmp")));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(target));
        }
        Assert.Equal(ClientType.Write, Block(client, "old", true));
        Assert.True(prefix.Concat(new byte[] { 1, 2 }).SequenceEqual(File.ReadAllBytes(target)));
    }

    [Fact]
    public async Task LargeWritesReleaseRetainedAndReopenedHandlesAfterCommit()
    {
        await using var server = new TransferServer();
        using var client = server.Connect(out var connection);
        var slots = WriterSlots();
        int moves = 0;
        using var listener = ObserveWindows("handle_moves", () => Interlocked.Increment(ref moves));
        var data = new byte[65536];
        new Random(84).NextBytes(data);
        Assert.Equal(16, slots.CurrentCount);
        Assert.Equal(ClientType.Write, Block(client, "first", bytes: data));
        Assert.Equal(15, slots.CurrentCount);
        Assert.Equal(ClientType.Write, Block(client, "second", bytes: data));
        Assert.Equal(15, slots.CurrentCount);
        Assert.Equal(ClientType.Write, Block(client, "first", bytes: data));
        Assert.Equal(ClientType.Write, Block(client, "first", true));
        Assert.Equal(16, slots.CurrentCount);

        var path = server.Files.GetFullName(new string('a', 40), "docs");
        Assert.True(data.Concat(data).Concat(new byte[] { 1, 2 }).SequenceEqual(File.ReadAllBytes(path)));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
        Assert.Equal(ClientType.Write, Block(client, "second", true));
        Assert.True(data.Concat(new byte[] { 1, 2 }).SequenceEqual(File.ReadAllBytes(path)));
        // The session suffix can take a folder part beyond MAX_PATH.
        var folder = new string('b', 40);
        var session = Guid.NewGuid().ToString("N");
        Assert.Equal(ClientType.Write, Block(client, session, folder: folder, bytes: data));
        Assert.Equal(ClientType.Write, Block(client, session, true, folder));
        if (OperatingSystem.IsWindows()) Assert.Equal(3, moves);

        Assert.Equal(ClientType.Write, Block(client, "partial", folder: new string('b', 40), bytes: data));
        Assert.Equal(15, slots.CurrentCount);
        client.Dispose();
        await ((Task)typeof(TcpClientContainer).GetProperty("Completion", Private).GetValue(connection))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(16, slots.CurrentCount);
        Assert.Empty(Directory.GetFiles(server.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task BusyWriterCacheFallsBackWithoutWaitingAndDrainsAtShutdown()
    {
        await using var server = new TransferServer();
        var slots = WriterSlots();
        var data = new byte[65536];
        var clients = new List<Client>();
        try
        {
            for (int i = 0; i < 17; i++)
            {
                var client = server.Connect(out _);
                clients.Add(client);
                Assert.Equal(ClientType.Write, Block(client, "slot" + i, bytes: data));
                Assert.Equal(Math.Max(0, 15 - i), slots.CurrentCount);
            }
            Assert.Equal(ClientType.Write, Block(clients[16], "slot16", true));
            Assert.Equal(0, slots.CurrentCount);
            await server.Stop();
            Assert.Equal(16, slots.CurrentCount);
            Assert.Empty(Directory.GetFiles(server.Root, "*.tmp", SearchOption.AllDirectories));
            var path = server.Files.GetFullName(new string('a', 40), "docs");
            Assert.True(data.Concat(new byte[] { 1, 2 }).SequenceEqual(File.ReadAllBytes(path)));
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    [Fact]
    public async Task IdleUploadExpiresEvenWhenConnectionRemainsOpen()
    {
        await using var server = new TransferServer();
        using var client = server.Connect(out var owner, "TcpUploadIdleSeconds");
        Assert.Equal(ClientType.Write, Block(client, "idle", bytes: new byte[65536]));
        Assert.Equal(15, WriterSlots().CurrentCount);
        var completion = (Task)typeof(TcpClientContainer).GetProperty("Completion", Private).GetValue(owner);
        await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(16, WriterSlots().CurrentCount);
        Assert.Empty(Directory.GetFiles(server.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task HeavyReadDoesNotBlockMetadataAndShutdownCancelsQueue()
    {
        await using var server = new TransferServer();
        using var slow = server.Connect(out var owner, "TcpHeavyOperations");
        using var queued = server.Connect(out _);
        using var fast = server.Connect(out _);
        string file = new string('c', 40);
        using (var input = new MemoryStream(new byte[8 * 1024 * 1024]))
            server.Files.SaveStream(input, file, null);
        var gate = Gate(owner, "Operations");
        Assert.Equal(1, gate.CurrentCount);
        string Command(TcpMessageType type) => JsonConvert.SerializeObject(new TcpCommonMessage
            { Type = type, RequestId = "r", ReadCommand = new ReadMessage { FileId = file } });
        slow.Send(Command(TcpMessageType.Read));
        Assert.True(SpinWait.SpinUntil(() => gate.CurrentCount == 0, 3000));
        queued.Send(Command(TcpMessageType.Read));
        fast.Send(Command(TcpMessageType.IsExists));
        Assert.True(fast.GetMessage("r").ReadCommand.IsExists);
        await server.Stop();
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(511)]
    [InlineData(512)]
    public async Task StopInterruptsIdleAndPartialReads(int length)
    {
        await using var server = new TransferServer();
        using var client = server.Connect(out var owner);
        if (length > 0)
        {
            var partial = new byte[length];
            partial[0] = (byte)'@';
            BitConverter.TryWriteBytes(partial.AsSpan(1), 3000);
            var socket = (System.Net.Sockets.TcpClient)typeof(Client).GetField("_clientSocket", Private).GetValue(client);
            await socket.GetStream().WriteAsync(partial);
        }
        await server.Stop();
        Assert.False(owner.IsRun());
    }

    [Fact]
    public async Task IncompleteFrameAndWaitingClientReleaseSlotOnStop()
    {
        await using var server = new TransferServer();
        using var first = server.Connect(out var owner, "TcpLargeFrames");
        using var second = server.Connect(out _);
        var gate = Gate(owner, "LargeFrames");
        Assert.Equal(1, gate.CurrentCount);
        var partial = new byte[8192];
        partial[0] = (byte)'@';
        BitConverter.TryWriteBytes(partial.AsSpan(1), 350000);
        foreach (var client in new[] { first, second })
        {
            var socket = (System.Net.Sockets.TcpClient)typeof(Client).GetField("_clientSocket", Private).GetValue(client);
            await socket.GetStream().WriteAsync(partial);
        }
        Assert.True(SpinWait.SpinUntil(() => gate.CurrentCount == 0, 3000));
        await server.Stop();
        Assert.Equal(1, gate.CurrentCount);
    }
}
