using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using Newtonsoft.Json;
using System.Reflection;
using Xunit;
using ClientType = FileStorage.Contracts.Rest.Impl.FileStorage.TcpMessageType;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public void TcpJsonPreservesEscapesAndRejectsTrailingObjects()
    {
        foreach (var assembly in new[] { typeof(TcpClientContainer).Assembly, typeof(ClientType).Assembly })
        {
            var parse = assembly.GetType("FileStorage.TcpJson", true)
                .GetMethod("Deserialize", BindingFlags.NonPublic | BindingFlags.Static)
                .MakeGenericMethod(typeof(TcpCommonMessage)).CreateDelegate<Func<string, TcpCommonMessage>>();
            var request = new TcpCommonMessage { RequestId = new string('я', 8193) + "\n\"#", Type = TcpMessageType.Write };
            var json = JsonConvert.SerializeObject(request);
            Assert.Equal(request.RequestId, parse(json).RequestId);
            Assert.ThrowsAny<JsonException>(() => parse(json + "{}"));
            Assert.ThrowsAny<JsonException>(() => parse(json[..^1]));
            Assert.Equal(request.RequestId, parse(json).RequestId);
        }
    }

    [Theory]
    [InlineData(false, false, 65535)]
    [InlineData(true, false, 262143)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TcpOverwriteChecksEntireContent(bool folder, bool multi, int length = 131072)
    {
        await using var server = new TransferServer();
        using var peer = server.Connect(out var connection);
        var folderId = folder ? new string('b', 40) : null;
        var id = new string('a', 40);
        var first = new byte[length];
        new Random(9).NextBytes(first);
        var last = new byte[] { 1, 2, 3 };
        void Upload()
        {
            Assert.Equal(ClientType.Write, Block(peer, "same", !multi, folderId, first));
            if (!multi) return;
            var uploads = typeof(TcpClientContainer).GetProperty("Uploads", Private).GetValue(connection);
            var writer = (FileStream)uploads.GetType().GetField("_writer", Private).GetValue(uploads);
            Assert.True(writer.IsAsync);
            Assert.Equal(ClientType.Write, Block(peer, "same", true, folderId, last));
        }
        Upload();
        var path = Directory.GetFiles(server.Root, id, SearchOption.AllDirectories).Single();
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        var stamp = File.GetLastWriteTimeUtc(path);
        Upload();
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        if (multi) last[^1] ^= 1;
        else first[^1] ^= 1;
        Upload();
        Assert.True((multi ? first.Concat(last) : first).SequenceEqual(File.ReadAllBytes(path)));
        first[0] ^= 1;
        Upload();
        Assert.Equal(first[0], File.ReadAllBytes(path)[0]);
        Assert.Empty(Directory.GetFiles(server.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TcpOverwriteWithUnevenBlocksChecksBytesOutsideProbes(bool folder)
    {
        await using var server = new TransferServer();
        using var peer = server.Connect(out _);
        string folderId = folder ? new string('b', 40) : null;
        const int block = 262143;
        var data = new byte[block * 5 + 32769];
        new Random(17).NextBytes(data);
        void Save()
        {
            for (int i = 0; i < data.Length; i += block)
            {
                int end = Math.Min(data.Length, i + block);
                Assert.Equal(ClientType.Write, Block(peer, "uneven", end == data.Length, folderId, data[i..end]));
            }
        }
        Save();
        var path = Directory.GetFiles(server.Root, new string('a', 40), SearchOption.AllDirectories).Single();
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        var stamp = File.GetLastWriteTimeUtc(path);
        Save();
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        foreach (int index in new[] { data.Length - 1, data.Length / 2, block + 3 })
        {
            data[index] ^= 1;
            Save();
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(path)));
        }
        Assert.Empty(Directory.GetFiles(server.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AsyncTcpReadHandlesCompressedRangesAndSplitSignature()
    {
        await using var server = new TransferServer();
        using var peer = server.Connect(out _);
        var id = new string('a', 40);
        var text = Enumerable.Repeat((byte)'A', 1048899).ToArray();
        text[^1] = (byte)'X';
        Assert.Equal(ClientType.Write, Block(peer, "zip", bytes: text[..3]));
        Assert.Equal(ClientType.Write, Block(peer, "zip", true, bytes: text[3..]));
        var path = server.Files.GetFullName(id, "docs");
        Assert.True(File.Exists(path + ".zip"));
        peer.Send(JsonConvert.SerializeObject(new TcpCommonMessage
        {
            RequestId = "tail", Type = TcpMessageType.Read, ReadCommand = new ReadMessage
            {
                FileId = id, StorageName = "docs", Offset = text.Length - 33, Length = 100
            }
        }));
        Assert.Equal(text[^33..], peer.GetMessage("tail").ReadCommand.Content);
        var plain = new byte[65536];
        new Random(6).NextBytes(plain);
        Assert.Equal(ClientType.Write, Block(peer, "plain", true, bytes: plain));
        Assert.False(File.Exists(path + ".zip"));
        var store = server.Factory.Get("docs");
        using var input = await (ValueTask<Stream>)store.GetType().GetMethod("OpenTcpReadAsync", Private)
            .Invoke(store, new object[] { id, CancellationToken.None });
        Assert.True(Assert.IsType<FileStream>(input).IsAsync);
        Assert.True(plain.SequenceEqual(File.ReadAllBytes(path)));
    }

    [Fact]
    public async Task StopCancelsPendingPathWaitBeforeCreatingFile()
    {
        await using var server = new TransferServer();
        using var peer = server.Connect(out var owner, "TcpHeavyOperations");
        var id = new string('a', 40);
        var path = server.Files.GetFullName(id, "docs") + "_held.tmp";
        var operations = Gate(owner, "Operations");
        var gate = HoldUpload(path);
        try
        {
            peer.Send(JsonConvert.SerializeObject(new TcpCommonMessage
            {
                RequestId = "blocked", Type = TcpMessageType.Write,
                WriteCommand = new WriteMessage { FileId = id, StorageName = "docs", SessionId = "held", Content = new byte[8192] }
            }));
            Assert.True(SpinWait.SpinUntil(() => operations.CurrentCount == 0, 3000));
            await server.Stop();
            Assert.Equal(1, operations.CurrentCount);
            Assert.False(File.Exists(path));
        }
        finally { gate.Dispose(); }
    }

    private static IDisposable HoldUpload(string path)
    {
        var type = typeof(FileStorageFactory).Assembly.GetType("FileStorage.Core.Helpers.PathLocks");
        var uploads = type.GetField("Uploads", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        return (IDisposable)type.GetMethod("Enter", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(uploads, new object[] { path });
    }
}
