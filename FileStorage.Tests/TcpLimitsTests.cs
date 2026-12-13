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

    private static ClientType Block(Client client, string session, bool close = false, string folder = null)
    {
        var id = Guid.NewGuid().ToString();
        client.Send(JsonConvert.SerializeObject(new TcpCommonMessage
        {
            RequestId = id, Type = TcpMessageType.Write,
            WriteCommand = new WriteMessage
            {
                FileId = new string('a', 40), SessionId = session, FolderId = folder,
                StorageName = folder == null ? "docs" : "folders", Content = new byte[] { 1, 2 }, IsClose = close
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

    [Fact]
    public async Task IdleUploadExpiresEvenWhenConnectionRemainsOpen()
    {
        await using var server = new TransferServer();
        using var client = server.Connect(out var owner, "TcpUploadIdleSeconds");
        Assert.Equal(ClientType.Write, Block(client, "idle"));
        var completion = (Task)typeof(TcpClientContainer).GetProperty("Completion", Private).GetValue(owner);
        await completion.WaitAsync(TimeSpan.FromSeconds(5));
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
