using System.Net;
using System.Net.Sockets;
using System.Text;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using FileStorage.Core.Interfaces;
using Newtonsoft.Json;
using Service.Registry.Common.Entities;
using Xunit;
using Client = FileStorage.Contracts.Rest.Impl.FileStorage.AsyncTcpStorageClient;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private static async Task WithTcpEndpoint(Func<TcpClientResponseSettings, string, Task> test)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Connection.Tcp.Port = 0;
        var logger = new Logger();
        using var factory = new FileStorageFactory(settings, new FileStorageVirtual(), logger);
        using var folders = new FolderStorageFactory(settings, new FileStorageVirtual(), logger);
        using var registry = new TcpClientRegistry(logger);
        var processor = new MessageProcessingService(registry, folders,
            new FolderStorageService(folders, null, settings, logger), logger,
            factory, new FileStorageService(factory, null, settings, logger));
        using var server = new TcpCommandServer(settings, registry, processor, logger);
        var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", Private).GetValue(server);
        var running = server.StartAsync();
        try
        {
            await test(new TcpClientResponseSettings
                { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }, root);
        }
        finally
        {
            server.Stop();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            folders.Dispose();
            factory.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class AsyncSource : MemoryStream
    {
        private readonly bool _pause;
        public readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly byte[] _bytes;
        public AsyncSource(byte[] bytes, bool pause = false) : base(bytes)
        {
            _bytes = bytes;
            _pause = pause;
        }
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(Span<byte> buffer) => throw new NotSupportedException();
        public override int ReadByte() => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (_pause && base.Position == base.Length)
            {
                Paused.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            int n = (int)Math.Min(Math.Min(1301, buffer.Length), base.Length - base.Position);
            _bytes.AsMemory((int)base.Position, n).CopyTo(buffer);
            base.Position += n;
            return n;
        }
    }

    private sealed class AsyncSink : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Assert.InRange(buffer.Length, 1, 65536);
            var copy = buffer.ToArray();
            base.Write(copy, 0, copy.Length);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public Task AsyncTcpRoundTripsConcurrentFilesAndFolders() => WithTcpEndpoint(async (endpoint, root) =>
    {
        await using var client = await Client.ConnectAsync(endpoint, 4);
        var sizes = new[] { 0, 1, 4095, 65536, 262143, 262144, 262145, 1048576, 1048577, 2097157 };
        await Task.WhenAll(sizes.Select(async (size, i) =>
        {
            string id = (i + 1).ToString("X40");
            string folder = i % 2 == 0 ? null : new string('A', 40);
            var bytes = new byte[size];
            new Random(size).NextBytes(bytes);
            using var input = new AsyncSource(bytes);
            await client.SaveBytesAsync(id, input, "docs", folder);
            Assert.True(input.CanRead);
            Assert.True(await client.ExistsAsync(id, "docs", folder));
            Assert.Equal(size, await client.GetSizeAsync(id, "docs", folder));
            var offset = Math.Max(0, size - 70000);
            Assert.Equal(bytes[offset..], await client.GetBytesAsync(id, offset, 70001, "docs", folder));
            using var sink = new AsyncSink();
            await client.WriteToStreamAsync(id, sink, "docs", folder);
            Assert.True(sink.CanWrite);
            Assert.True(bytes.SequenceEqual(sink.ToArray()));
            if (folder == null)
            {
                var next = (i + 100).ToString("X40");
                await client.MoveAsync(id, next, "docs");
                id = next;
            }
            else
            {
                var next = new string('B', 40);
                await client.MoveToFolderAsync(id, folder, next, "docs");
                folder = next;
            }
            Assert.True(await client.ExistsAsync(id, "docs", folder));
            await client.DeleteAsync(id, "docs", folder);
            Assert.False(await client.ExistsAsync(id, "docs", folder));
        }));
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    [Fact]
    public Task AsyncTcpParallelLeaseAndCancellationAreIsolated() => WithTcpEndpoint(async (endpoint, root) =>
    {
        await using var client = await Client.ConnectAsync(endpoint, 2);
        using var first = new AsyncSource(new byte[262145], true);
        using var second = new AsyncSource(new byte[262145], true);
        using var cancel = new CancellationTokenSource();
        string id = new string('A', 40);
        var blocked = client.SaveBytesAsync(id, first, cancellationToken: cancel.Token);
        await first.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await client.ExistsAsync(id).WaitAsync(TimeSpan.FromSeconds(5)));
        var blockedToo = client.SaveBytesAsync(new string('B', 40), second);
        await second.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var queued = new CancellationTokenSource();
        var waiting = client.ExistsAsync(id, cancellationToken: queued.Token);
        Assert.False(waiting.IsCompleted);
        queued.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        await client.SaveBytesAsync(id, new byte[] { 7, 9 });
        Assert.Equal(2, await client.GetSizeAsync(id));
        using var pendingInput = new AsyncSource(Array.Empty<byte>(), true);
        var pending = client.SaveBytesAsync(new string('C', 40), pendingInput);
        await pendingInput.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var another = client.ExistsAsync(id);
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blockedToo);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => another);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ExistsAsync(id));
        Assert.True(SpinWait.SpinUntil(() => !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(), 5000));
    });

    [Fact]
    public Task AsyncTcpQueues1024RequestsOnFourConnections() => WithTcpEndpoint(async (endpoint, root) =>
    {
        await using var client = await Client.ConnectAsync(endpoint, 4);
        var id = new string('A', 40);
        var folder = new string('B', 40);
        await client.SaveBytesAsync(id, new byte[17], "files");
        await client.SaveBytesAsync(id, new byte[29], "folders", folder);
        Assert.Equal(1, await client.GetCountAsync("files"));
        Assert.Equal(1, await client.GetCountAsync("folders", true));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteAsync("", "folders", folder));
        Assert.True(await client.ExistsAsync(id, "folders", folder));
        var tasks = Enumerable.Range(0, 1024).Select(i => i % 2 == 0
            ? client.GetSizeAsync(id, "files")
            : client.GetSizeAsync(id, "folders", folder)).ToArray();
        var result = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        for (int i = 0; i < result.Length; i++) Assert.Equal(i % 2 == 0 ? 17L : 29L, result[i]);
    });

    [Fact]
    public async Task AsyncTcpCancelsIncompleteHandshake()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var cancel = new CancellationTokenSource();
            var endpoint = new TcpClientResponseSettings
                { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
            var opening = Client.ConnectAsync(endpoint, cancellationToken: cancel.Token);
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            var buffer = new byte[1024];
            var parser = new TcpFrameReader();
            while (true)
            {
                int n = await peer.GetStream().ReadAsync(buffer.AsMemory(), timeout.Token);
                Assert.True(n > 0);
                if (parser.Append(buffer, n).Count > 0) break;
            }
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            Assert.Equal(0, await peer.GetStream().ReadAsync(buffer.AsMemory(), timeout.Token));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task AsyncTcpRejectsWrongRequestIdBeforeWritingAndReopens()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        try
        {
            async Task Reply(NetworkStream stream, bool wrong)
            {
                var parser = new TcpFrameReader();
                var bytes = new byte[1024];
                string json = null;
                while (json == null)
                {
                    int n = await stream.ReadAsync(bytes.AsMemory(), ct);
                    if (n == 0) throw new EndOfStreamException();
                    json = parser.Append(bytes, n).SingleOrDefault();
                }
                var cmd = JsonConvert.DeserializeObject<TcpCommonMessage>(json);
                if (cmd.Type == TcpMessageType.OpenConnection) cmd.Type = TcpMessageType.Ok;
                else if (wrong)
                {
                    cmd.RequestId = "wrong";
                    cmd.ReadCommand.Content = new byte[70000];
                }
                else cmd.ReadCommand.IsExists = true;
                var frame = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(cmd)).AddHeader();
                await stream.WriteAsync(frame.AsMemory(0, 2), ct);
                await stream.WriteAsync(frame.AsMemory(2), ct);
            }
            async Task Serve()
            {
                for (int i = 0; i < 2; i++)
                {
                    using var peer = await listener.AcceptTcpClientAsync(ct);
                    await Reply(peer.GetStream(), false);
                    await Reply(peer.GetStream(), i == 0);
                }
            }
            var server = Serve();
            var endpoint = new TcpClientResponseSettings
                { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
            await using var client = await Client.ConnectAsync(endpoint, 1, ct);
            using var output = new MemoryStream();
            await Assert.ThrowsAsync<InvalidDataException>(() => client.WriteToStreamAsync("id", output, cancellationToken: ct));
            Assert.Equal(0, output.Length);
            Assert.True(await client.ExistsAsync("id", cancellationToken: ct));
            await server;
        }
        finally { listener.Stop(); }
    }
}
