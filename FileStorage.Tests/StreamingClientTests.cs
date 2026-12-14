using System.Net;
using System.Net.Sockets;
using System.Text;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core.Interfaces;
using Newtonsoft.Json;
using Xunit;
using Client = FileStorage.Contracts.Rest.Impl.FileStorage.CommandTcpSocketClient;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private static Client ConnectedClient(out TcpClient server)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var client = new Client(((IPEndPoint)listener.LocalEndpoint).Port);
            typeof(Client).GetField("_ip", Private).SetValue(client, "127.0.0.1");
            client.Connect(true);
            server = listener.AcceptTcpClient();
            return client;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task ShortRepliesRespectFrameBoundariesAndDisconnectOnPartialHeader()
    {
        using var client = ConnectedClient(out var peer);
        using var server = peer;
        var stream = server.GetStream();
        foreach (int length in new[] { 4095, 4096, 4097 })
        {
            var json = "{\"RequestId\":\"one\"}".PadRight(length);
            var first = Encoding.UTF8.GetBytes(json).AddHeader();
            var next = Encoding.UTF8.GetBytes("{\"RequestId\":\"two\"}").AddHeader();
            await stream.WriteAsync(new byte[] { 1, 2, 3 });
            await stream.WriteAsync(first.AsMemory(0, 2));
            await stream.WriteAsync(first.Skip(2).Concat(next).ToArray());
            Assert.Equal("one", client.GetMessage("one").RequestId);
            Assert.Equal("two", client.GetMessage("two").RequestId);
        }
        await stream.WriteAsync(new byte[] { (byte)'@', 42 });
        server.Client.Shutdown(SocketShutdown.Send);
        Assert.Throws<EndOfStreamException>(() => client.GetMessage("missing"));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ClientReadsFragmentedAndPipelinedBase64AcrossBlockBoundaries()
    {
        using var client = ConnectedClient(out var peer);
        using var server = peer;
        var stream = server.GetStream();
        foreach (int size in new[] { 0, 1, 16383, 16384, 16385, 49149, 49150, 49151, 49152, 49153, 98303, 98304, 98305, 1048576 })
        {
            byte[] data = new byte[size];
            new Random(size).NextBytes(data);
            string id = "ключ#@\"Content\":\"";
            var json = JsonConvert.SerializeObject(new TcpCommonMessage
            {
                RequestId = id, Type = TcpMessageType.Read,
                ReadCommand = new ReadMessage { FileId = "юникод", Content = data, IsPartial = true, Offset = 7 }
            });
            var frame = Encoding.UTF8.GetBytes(json).AddHeader();
            var next = Encoding.UTF8.GetBytes("{\"RequestId\":\"next\",\"ReadCommand\":{\"Content\":null}}").AddHeader();
            var send = Task.Run(async () =>
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"RequestId\":\"late\"}").AddHeader());
                for (int i = 0; i < frame.Length; i += 1379)
                    await stream.WriteAsync(frame.AsMemory(i, Math.Min(frame.Length - i, 1379)));
                await stream.WriteAsync(next);
            });
            var read = client.GetMessage(id).ReadCommand;
            Assert.True(data.SequenceEqual(read.Content));
            Assert.True(read.IsPartial);
            Assert.Equal(7, read.Offset);
            Assert.Null(client.GetMessage("next").ReadCommand.Content);
            await send;
        }
    }

    [Fact]
    public async Task BufferedRangePreservesJsonNetFallbacks()
    {
        using var client = ConnectedClient(out var peer);
        using var server = peer;
        var data = Enumerable.Repeat((byte)255, 16384).ToArray();
        var content = Convert.ToBase64String(data);
        async Task<byte[]> Read(string fields)
        {
            var json = "{\"RequestId\":\"r\",\"ReadCommand\":{" + fields + "}}";
            var write = server.GetStream().WriteAsync(Encoding.UTF8.GetBytes(json).AddHeader());
            var reply = client.GetMessage("r");
            await write;
            return reply.ReadCommand.Content;
        }

        Assert.Equal(data, await Read("\"Content\":\"" + content.Insert(16, "    ") + "\""));
        Assert.Equal(data, await Read("\"Content\":\"" + content.Replace("/", "\\/") + "\""));
        Assert.Equal(new byte[] { 1 }, await Read("\"Content\":\"" + content + "\",\"content\":\"AQ==\""));
        Assert.Null(await Read("\"Content\":\"" + content + "\",\"Cont\\u0065nt\":null"));
    }

    [Fact]
    public async Task ClientAcceptsLegacyWholeFileEscapesAndLargeMetadata()
    {
        using var client = ConnectedClient(out var peer);
        using var server = peer;
        byte[] bytes = Enumerable.Repeat((byte)255, 100000).ToArray();
        string content = Convert.ToBase64String(bytes).Insert(70000, "\\");
        foreach (var encoded in new[] { content, Convert.ToBase64String(bytes) })
        {
            string suffix = new string('я', 40000);
            string json = "{\"RequestId\":\"r\",\"ReadCommand\":{\"Content\":\"" + encoded +
                "\",\"StorageName\":\"" + suffix + "\"}}";
            var write = server.GetStream().WriteAsync(Encoding.UTF8.GetBytes(json).AddHeader());
            var read = client.GetMessage("r").ReadCommand;
            await write;
            Assert.False(read.IsPartial);
            Assert.True(bytes.SequenceEqual(read.Content));
            Assert.Equal(suffix, read.StorageName);
        }
    }

    [Fact]
    public async Task TruncatedContentClosesConnectionAndBadTerminatorSkipsFrame()
    {
        using var client = ConnectedClient(out var peer);
        using var server = peer;
        var bad = Encoding.UTF8.GetBytes("{\"RequestId\":\"r\"}").AddHeader();
        bad[^1] = (byte)'!';
        var stream = server.GetStream();
        await stream.WriteAsync(bad);
        var frame = Encoding.UTF8.GetBytes("{\"RequestId\":\"r\",\"ReadCommand\":{\"Content\":\"" +
            new string('A', 200000) + "\"}}").AddHeader();
        var send = Task.Run(async () =>
        {
            await stream.WriteAsync(frame.AsMemory(0, 150000));
            server.Client.Shutdown(SocketShutdown.Send);
        });
        Assert.Throws<EndOfStreamException>(() => client.GetMessage("r"));
        await send;
        Assert.False(client.IsConnected);
    }

    [Fact]
    public void PackedJournalPreservesCaseFoldersLastRowAndPendingIdentity()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var log = new FileStorageLog(root);
            string dir = Directory.CreateDirectory(Path.Combine(log.GetRootLogDir(), "202401")).FullName;
            string upper = new string('A', 40), lower = upper.ToLowerInvariant(), mixed = "a" + upper[1..];
            var stamp = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc).AddTicks(123);
            File.WriteAllLines(Path.Combine(dir, "202401.log"), new[]
            {
                $"{stamp:O};{upper};one;1;3", $"{stamp:O};{upper};two;1;4", $"{stamp:O};{mixed};1;5",
                $"{stamp:O};{lower};;1;6", $"{stamp.AddTicks(1):O};{lower};;1;7"
            });
            var last = log.GetLast();
            Assert.Same(last, log.GetLast());
            Assert.Equal(lower, last.Id);
            Assert.Equal(7, last.Size);
            Assert.Equal(DateTimeKind.Utc, last.Time.Kind);
            Assert.Equal(stamp.AddTicks(1), log.GetDateById(lower));
            Assert.Equal(stamp, log.GetDateById(mixed));
            var rows = log.GetAll();
            Assert.Equal(4, rows.Count);
            Assert.Equal(2, rows.Count(row => row.Id == upper));
            log.Write(EventType.FileSave, upper, 42, null);
            Assert.Equal(42, log.GetLast().Size);
            Assert.Equal(7, last.Size);
        }
        finally { Directory.Delete(root, true); }
    }
}
