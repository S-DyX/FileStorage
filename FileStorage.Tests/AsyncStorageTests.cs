using FileStorage.Core;
using FileStorage.Contracts.Impl.Connections;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private sealed class AsyncOnly : Stream
    {
        private readonly byte[] _bytes;
        private readonly CancellationTokenSource _cancel;
        private int _offset;
        internal AsyncOnly(byte[] bytes, CancellationTokenSource cancel = null) => (_bytes, _cancel) = (bytes, cancel);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Length => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long length) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous read");
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            int n = Math.Min(4093, Math.Min(_bytes.Length - _offset, buffer.Length));
            _bytes.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            if (_offset > 4096) _cancel?.Cancel();
            return n;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AsyncStorageKeepsDataOnCancellationAndSupportsRanges(bool compressed)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = compressed;
        settings.Compression.CompressUnknown = true;
        var id = new string('a', 40);
        var info = new FolderStorageInfo { FileId = id, FolderId = new string('b', 40) };
        var bytes = Enumerable.Repeat((byte)'A', 1048581).ToArray();
        bytes[^1] = 9;
        try
        {
            using var files = new Core.FileStorage("files", settings, new FileStorageVirtual(), new Logger());
            using var folders = new FolderStorage("folders", settings, new FileStorageVirtual(), new Logger());
            Assert.Equal(bytes.Length, (await files.SaveStreamAsync(new AsyncOnly(bytes), id)).Length);
            await folders.SaveAsync(new AsyncOnly(bytes), info);
            Assert.Equal(compressed, File.Exists(files.GetFullFileName(id) + ".zip"));
            Assert.Equal(compressed, File.Exists(folders.GetFullFileName(info) + ".zip"));
            using (var stream = files.GetStream(id))
            {
                if (compressed && Environment.GetEnvironmentVariable("FILESTORAGE_ArchiveCacheBytes") == "0")
                    Assert.Equal("ArchiveEntryStream", stream.GetType().Name);
                stream.Seek(-1, SeekOrigin.End);
                Assert.Equal(9, stream.ReadByte());
                stream.Position = 0;
                Assert.Equal(65, stream.ReadByte());
                var tail = new byte[1];
                stream.Position = bytes.Length - 1;
                Assert.Equal(1, await stream.ReadAsync(tail));
                Assert.Equal(9, tail[0]);
            }
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                files.SaveAsync(new AsyncOnly(bytes, cancel), id, cancel.Token));
            using var second = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                folders.SaveAsync(new AsyncOnly(bytes, second), info, second.Token));
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
            var range = new byte[8];
            Assert.Equal(3, await files.ReadAsync(id, range, bytes.Length - 3));
            Assert.Equal(9, range[2]);
            Assert.Equal(0, await folders.ReadAsync(info, range, bytes.Length + 1));
            Assert.Equal(1, await folders.ReadAsync(info, range, bytes.Length - 1));
            Assert.Equal(9, range[0]);
            using var sink = new MemoryStream();
            await files.CopyToAsync(id, sink);
            Assert.True(bytes.SequenceEqual(sink.ToArray()));
            await files.AppendAsync(new byte[] { 42 }, id);
            await folders.AppendAsync(new byte[] { 42 }, info);
            Assert.Equal(bytes.Length + 1, files.GetSize(id));
            Assert.Equal(bytes.Length + 1, folders.GetSize(info));
            sink.SetLength(0);
            await folders.CopyToAsync(info, sink);
            Assert.True(bytes.Append((byte)42).SequenceEqual(sink.ToArray()));
            using var input = new MemoryStream(bytes);
            input.Position = 5;
            Assert.Equal(files.GetHash(input), await files.GetHashAsync(input));
            Assert.Equal(5, input.Position);
            input.Position = 0;
            var saved = await files.SaveAsHashAsync(new AsyncOnly(bytes));
            Assert.Equal(files.GetHash(input), saved.StorageId);
            Assert.Equal(bytes.Length, saved.Length);
            Assert.Equal(saved.StorageId, (await files.SaveAsHashAsync(new AsyncOnly(bytes))).StorageId);
            await files.SaveAsync(bytes, id);
            await files.SaveAsync(bytes, id);
            bytes[^1] = 27;
            await files.SaveAsync(bytes, id);
            Assert.Equal(1, await files.ReadAsync(id, range, bytes.Length - 1));
            Assert.Equal(27, range[0]);
            Assert.NotNull(folders.GetLogDateById(info));
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ArchiveReadsRespectAggregateQuotaAndRetainSeek()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Compression.CompressUnknown = true;
        try
        {
            using var storage = new Core.FileStorage("docs", settings, new FileStorageVirtual(), new Logger());
            var ids = new[] { new string('c', 40), new string('d', 40) };
            var bytes = Enumerable.Repeat((byte)'Z', 1100000).ToArray();
            foreach (var id in ids) await storage.SaveAsync(bytes, id);
            using var first = storage.GetStream(ids[0]);
            using var second = storage.GetStream(ids[1]);
            if (Environment.GetEnvironmentVariable("FILESTORAGE_ArchiveCacheBytes") == "1500000")
            {
                Assert.IsType<FileStream>(first);
                Assert.Equal("ArchiveEntryStream", second.GetType().Name);
            }
            second.Position = bytes.Length - 1;
            Assert.Equal(90, second.ReadByte());
            second.Position = 0;
            using var output = new MemoryStream();
            await second.CopyToAsync(output);
            Assert.True(bytes.SequenceEqual(output.ToArray()));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LegacyClientHandlesFragmentedFramesAndClosesOnEof()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var settings = new FileStorageSettings(Path.GetTempPath());
            settings.Connection.Tcp.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var client = new TcpSocketHotelClient(settings);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.EventRobotMessage += messages =>
            {
                if (messages.Any(m => m.RequestId == "second")) done.TrySetResult(true);
            };
            var auth = Task.Run(client.Auth);
            using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var stream = peer.GetStream();
            await stream.ReadAsync(new byte[4096]);
            byte[] Frame(string id) => JsonSerializer.SerializeToUtf8Bytes(
                new TcpCommonMessage { RequestId = id, Type = TcpMessageType.Ok }).AddHeader();
            var frames = Frame("auth").Concat(Frame("second")).ToArray();
            await stream.WriteAsync(frames.AsMemory(0, 3));
            await stream.WriteAsync(frames.AsMemory(3));
            await auth.WaitAsync(TimeSpan.FromSeconds(5));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            peer.Dispose();
            Assert.True(SpinWait.SpinUntil(() => client.ClientSocket == null, 3000));
            Assert.False(client.IsAuth);
        }
        finally { listener.Stop(); }
    }
}
