using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using Newtonsoft.Json;
using Service.Registry.Common.Entities;
using Client = FileStorage.Contracts.Rest.Impl.FileStorage;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private sealed class ForwardOnly : MemoryStream
    {
        public ForwardOnly(byte[] input) : base(input) { }
        public override bool CanSeek => false;
        public override int ReadByte() => throw new NotSupportedException();
        public override long Length => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(113, count));
    }

    private sealed class BoundedSink : MemoryStream
    {
        public bool Fail { get; set; }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Fail) throw new IOException("Sink failure");
            Assert.InRange(count, 1, 65536);
            base.Write(buffer, offset, count);
        }
    }

    [Fact]
    public void UploadFrameMatchesOriginalJsonAndHeader()
    {
        var send = typeof(Client.TcpFileStorageService).Assembly.GetType("FileStorage.Contracts.Rest.Impl.FileStorage.TcpTransfer")
            .GetMethod("SendFrame", BindingFlags.Static | BindingFlags.NonPublic);
        foreach (int length in new[] { 0, 1, 2, 3, 65535, 65536, 262142, 262143, 262144 })
        {
            var bytes = new byte[length];
            new Random(length).NextBytes(bytes);
            var request = new Client.TcpCommonMessage
            {
                RequestId = "файл@#\"\\", Type = Client.TcpMessageType.Write,
                WriteCommand = new Client.WriteMessage
                {
                    FileId = "test", FolderId = "папка", Content = bytes, IsClose = length % 2 == 0,
                    SessionId = "a-b-c", StorageName = length == 2 ? new string('я', 80000) : "storage"
                }
            };
            using var output = new MemoryStream();
            send.Invoke(null, new object[] { output, request });
            var expected = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(request)).AddHeader();
            Assert.True(expected.SequenceEqual(output.ToArray()));
        }
    }

    [Fact]
    public void UploadFrameUsesOnlyValidPrefixEvenOnMetadataFallback()
    {
        var send = typeof(Client.TcpFileStorageService).Assembly.GetType("FileStorage.Contracts.Rest.Impl.FileStorage.TcpTransfer")
            .GetMethod("SendFrame", BindingFlags.Static | BindingFlags.NonPublic);
        var count = typeof(Client.WriteMessage).GetField("BufferCount", Private);
        var buffer = new byte[262144];
        new Random(7).NextBytes(buffer);
        foreach (int length in new[] { 0, 1, 2, 4096, 65535, 262143 })
        {
            var write = new Client.WriteMessage { Content = buffer[..length], IsClose = true,
                StorageName = length == 2 ? new string('я', 80000) : "docs" };
            var request = new Client.TcpCommonMessage { Type = Client.TcpMessageType.Write, WriteCommand = write };
            var expected = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(request)).AddHeader();
            write.Content = buffer;
            count.SetValue(write, length);
            using var output = new MemoryStream();
            send.Invoke(null, new object[] { output, request });
            Assert.True(expected.SequenceEqual(output.ToArray()));
        }
    }

    [Fact]
    public void ComparisonChecksTheLastPartialBlockAndLength()
    {
        var first = Path.GetTempFileName();
        var second = Path.GetTempFileName();
        try
        {
            foreach (int length in new[] { 0, 1, 65535, 65536, 65537, 131075 })
            {
                var data = new byte[length];
                new Random(length).NextBytes(data);
                File.WriteAllBytes(first, data);
                File.WriteAllBytes(second, data);
                Assert.True(Core.Helpers.StreamHelper.FilesAreEqual(first, second));
                File.WriteAllBytes(second, new byte[length + 1]);
                Assert.False(Core.Helpers.StreamHelper.FilesAreEqual(first, second));
                if (length == 0) continue;
                data[^1] ^= 1;
                File.WriteAllBytes(second, data);
                Assert.False(Core.Helpers.StreamHelper.FilesAreEqual(first, second));
            }
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
    }

    [Theory]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(8192)]
    [InlineData(8193)]
    [InlineData(350000)]
    public void ReaderReservesOnlyLargeFramesAndShrinksAfterUse(int length)
    {
        var reader = new TcpFrameReader();
        var type = reader.GetType();
        var receive = type.GetMethod("ReceiveBuffer", Private).CreateDelegate<Func<Memory<byte>>>(reader);
        var parse = type.GetMethod("ParseText", Private).CreateDelegate<Func<int, List<string>>>(reader);
        var needsSlot = type.GetProperty("NeedsLargeBuffer", Private);
        var text = new string('x', length - 6);
        var frame = Encoding.UTF8.GetBytes(text).AddHeader();
        Assert.Equal(512, receive().Length);
        var commands = new List<string>();
        int offset = 0;
        while (offset < length)
        {
            Assert.Equal(offset >= 512 && length > 8192, (bool)needsSlot.GetValue(reader));
            var buffer = receive();
            int take = Math.Min(Math.Min(buffer.Length, 1987), length - offset);
            Assert.True(take > 0);
            frame.AsMemory(offset, take).CopyTo(buffer);
            commands.AddRange(parse(take));
            offset += take;
        }
        Assert.Equal(text, Assert.Single(commands));
        Assert.False((bool)needsSlot.GetValue(reader));
        Assert.Equal(512, receive().Length);
    }

    [Fact]
    public void DirectReceivePreservesNextFrameAndReleasesLargeBuffers()
    {
        var reader = new TcpFrameReader();
        var type = reader.GetType();
        var receive = type.GetMethod("ReceiveBuffer", Private).CreateDelegate<Func<Memory<byte>>>(reader);
        var parse = type.GetMethod("ParseReceived", Private)
            .CreateDelegate<Func<int, List<(string Json, byte[] Content, int Count)>>>(reader);
        var release = type.GetMethod("ReleaseBuffer", Private).CreateDelegate<Action>(reader);
        var poolMarker = type.GetField("_smallBuffer", Private);
        type.GetProperty("PoolWrites", Private).SetValue(reader, true);
        var payloadField = type.GetField("_payload", Private);
        var returnPayload = type.GetMethod("ReleasePayload", Private).CreateDelegate<Action>(reader);
        var data = new byte[262144];
        new Random(9).NextBytes(data);
        byte[] Frame(byte[] content) => Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new TcpCommonMessage
        {
            RequestId = "large", Type = TcpMessageType.Write,
            WriteCommand = new WriteMessage { Content = content, FileId = "test" }
        })).AddHeader();

        foreach (var payload in new[] { data, new byte[65536], new byte[65535], new byte[600000] })
        {
            byte[] frame = Frame(payload);
            byte[] next = Encoding.UTF8.GetBytes("{\"RequestId\":\"next\"}").AddHeader();
            var bytes = frame.Concat(next).ToArray();
            int position = 0;
            var results = new List<(string Json, byte[] Content, int Count)>();
            while (position < bytes.Length)
            {
                var target = receive();
                int stop = position < frame.Length + 3 ? frame.Length + 3 : bytes.Length;
                int count = Math.Min(target.Length, Math.Min(stop - position, 15731));
                bytes.AsMemory(position, count).CopyTo(target);
                position += count;
                results.AddRange(parse(count));
            }
            Assert.Equal(2, results.Count);
            Assert.True(payload.AsSpan().SequenceEqual(results[0].Content.AsSpan(0, results[0].Count)));
            if (payload.Length is 65535 or 65536 or 262144) Assert.Same(results[0].Content, payloadField.GetValue(reader));
            else Assert.Null(payloadField.GetValue(reader));
            returnPayload();
            returnPayload();
            Assert.Null(payloadField.GetValue(reader));
            Assert.Equal("next", JsonConvert.DeserializeObject<TcpCommonMessage>(results[1].Json).RequestId);
            Assert.Null(poolMarker.GetValue(reader));
        }

        // Разрыв соединения после начала большого кадра.
        var first = receive();
        Frame(data).AsMemory(0, first.Length).CopyTo(first);
        Assert.Empty(parse(first.Length));
        Assert.Null(poolMarker.GetValue(reader));
        receive();
        Assert.NotNull(poolMarker.GetValue(reader));
        release();
        release();
        Assert.Null(poolMarker.GetValue(reader));
    }

    [Fact]
    public async Task FilesAndFoldersRoundTripWithoutSeekingOrWholeResponseWrites()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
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
        var running = Task.Run(server.Start);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => listener.Server.IsBound, 5000));
            var endpoint = new TcpClientResponseSettings
                { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
            using var files = new Client.TcpFileStorageService(endpoint);
            using var dirs = new Client.TcpFolderStorageService(endpoint);
            foreach (int size in new[] { 0, 1, 4095, 8192, 32768, 49000, 65535, 65536, 65537, 131072, 262143, 262144, 262145, 524288, 1048583 })
            {
                var data = new byte[size];
                new Random(size).NextBytes(data);
                string name = "тест" + size;
                string id = files.GetIdByExternal(name);
                using var input = new ForwardOnly(data);
                files.Write(name, "docs", input, "s1");
                Assert.True(input.CanRead);
                Assert.True(files.Exists(id, "docs"));
                using var sink = new BoundedSink();
                if (size == 1048583)
                {
                    sink.Fail = true;
                    Assert.Throws<IOException>(() => files.WriteToStream(id, "docs", sink));
                    sink.Fail = false;
                }
                files.WriteToStream(id, "docs", sink);
                Assert.True(data.SequenceEqual(sink.ToArray()));

                using var other = new ForwardOnly(data);
                if (size == 131072 || size == 262145) dirs.Write("папка", name, "images", data, "s2");
                else dirs.Write("папка", name, "images", other, "s2");
                Assert.True(dirs.IsExists("папка", name, "images"));
                using var copy = new BoundedSink();
                dirs.Read("папка", name, "images", copy);
                Assert.True(data.SequenceEqual(copy.ToArray()));
                if (size > 65536)
                    Assert.True(data.Skip(65530).Take(12).SequenceEqual(dirs.Read("папка", name, 65530, 12, "images")));
            }
            var commandClient = (Client.CommandTcpSocketClient)typeof(Client.TcpFileStorageService)
                .GetField("_client", Private).GetValue(files);
            var requests = new List<string>();
            commandClient.EventSentMessage += command =>
            {
                if (command.ReadCommand != null) requests.Add(command.Type.ToString());
            };
            // Остаток MemoryStream может быть короче исходного массива.
            foreach (int length in new[] { 0, 1, 65535, 65536, 262144, 262145, 1048575, 1048576, 1048577 })
            {
                var data = new byte[length + 29];
                new Random(length).NextBytes(data);
                using var input = new MemoryStream(data, 12, length + 5, false) { Position = 5 };
                string id = files.GetIdByExternal("window-" + length);
                files.SaveBytes(id, "docs", input, "window");
                Assert.Equal(input.Length, input.Position);
                using var output = new MemoryStream();
                requests.Clear();
                files.WriteToStream(id, "docs", output);
                Assert.Equal(length < 1048576 ? new[] { "Read" } :
                    length == 1048576 ? new[] { "Read", "GetSize" } : new[] { "Read", "GetSize", "Read" }, requests);
                Assert.True(data.AsSpan(17, length).SequenceEqual(output.ToArray()));
            }
            await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(() =>
            {
                using var peer = new Client.TcpFileStorageService(endpoint);
                var socket = (Client.CommandTcpSocketClient)typeof(Client.TcpFileStorageService)
                    .GetField("_client", Private).GetValue(peer);
                var chunks = new List<(int Size, bool Close)>();
                var observed = new List<byte[]>();
                socket.EventSentMessage += message =>
                {
                    if (message.WriteCommand is { } write)
                    {
                        chunks.Add((write.Content.Length, write.IsClose));
                        observed.Add(write.Content);
                    }
                };
                var data = new byte[1024 * 1024 + index];
                new Random(index).NextBytes(data);
                string id = peer.GetIdByExternal("parallel-" + index);
                using var source = new MemoryStream(data);
                peer.SaveBytes(id, "docs", source, "parallel");
                Assert.Equal(index == 0 ? 4 : 5, chunks.Count);
                Assert.True(data.SequenceEqual(observed.SelectMany(bytes => bytes)));
                Assert.All(chunks.SkipLast(1), chunk => Assert.Equal((262144, false), chunk));
                Assert.Equal((index == 0 ? 262144 : index, true), chunks.Last());
                using var output = new BoundedSink();
                peer.WriteToStream(id, "docs", output);
                Assert.True(data.SequenceEqual(output.ToArray()));
            })));
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            server.Stop();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            folders.Dispose();
            factory.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
