using System.Reflection;
using System.Text;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using FileStorage.Core.Entities;
using FileStorage.Core.Interfaces;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private sealed class ShortReads : MemoryStream
    {
        public ShortReads(byte[] bytes) : base(bytes) { }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 137)], token);
    }

    [Fact]
    public async Task StreamedFramesMatchBufferedFramesIncludingPaddingAndEscapes()
    {
        var method = typeof(TcpClientContainer).Assembly.GetType("FileStorage.Contracts.Impl.Connections.TcpReadFrame")
            .GetMethod("WriteAsync", BindingFlags.Static | BindingFlags.NonPublic);
        foreach (int length in new[] { 0, 1, 2, 3, 49151, 49152, 49153, 98303, 98304, 98305, 131073, 196608 })
        {
            var bytes = new byte[length];
            new Random(length).NextBytes(bytes);
            var reply = new TcpCommonMessage
            {
                RequestId = length == 98305 ? new string('я', 1800) : "юникод\"\\#", Type = TcpMessageType.Read,
                ReadCommand = new ReadMessage { FileId = "a\"b", Content = Array.Empty<byte>() }
            };
            using var output = new MemoryStream();
            using var source = new ShortReads(bytes);
            Task Send() => (Task)method.Invoke(null, new object[] { output, reply, source, length });
            await Send();
            reply.ReadCommand.Content = bytes;
            using var expected = SocketExt.SerializeFrame(reply);
            Assert.True(expected.ToArray().SequenceEqual(output.ToArray()));
            reply.ReadCommand.Content = Array.Empty<byte>();
            if (length > 0) await Assert.ThrowsAsync<EndOfStreamException>(Send);
        }
    }

    [Fact]
    public void CleanupPreservesLegacyRowsAndWritesAcrossFlushBoundary()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var log = new FileStorageLog(root);
            string dir = Directory.CreateDirectory(Path.Combine(log.GetRootLogDir(), "202401")).FullName;
            File.WriteAllLines(Path.Combine(dir, "202401.log"), new[]
            {
                "broken", "2022-01-01T00:00:00Z;expired;1", "2024-01-01T00:00:00Z;old;1;42",
                "2024-01-01T00:00:01Z;三;1", $"2024-01-01T00:00:02Z;{new string('a', 300)};folder;1;9"
            }, Encoding.UTF8);
            void Delete(EventMessage item)
            {
                Assert.Equal("expired", item.Id);
                for (int i = 0; i < 4100; i++)
                    log.Write(EventType.FileSave, i.ToString("X40"), 1, null);
            }
            typeof(FileStorageLog).GetMethod("ClearExpired", Private).Invoke(log, new object[]
            {
                new DateTime(2023, 1, 1), false, (Action<EventMessage>)Delete,
                (Action<DateTime, Func<string, bool>>)((_, _) => { }), 1
            });
            using var reopened = new FileStorageLog(root);
            var rows = reopened.GetAll().ToDictionary(x => x.Id);
            Assert.Equal(4103, rows.Count);
            Assert.Equal(42, rows["old"].Size);
            Assert.Equal(0, rows["三"].Size);
            Assert.Equal("folder", rows[new string('a', 300)].FolderId);
            Assert.Equal(4099.ToString("X40"), reopened.GetLast().Id);
            Assert.Equal(4103, Directory.GetFiles(root, "*.log", SearchOption.AllDirectories)
                .Sum(path => File.ReadLines(path).Count()));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CleanupRespectsResavesAndFolderIdentity(bool folders)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new FileStorageSettings(root);
            using var files = new Core.FileStorage("files", settings, new FileStorageVirtual(), null);
            using var dirs = new FolderStorage("folders", settings, new FileStorageVirtual(), null);
            var log = folders ? Journal(dirs) : Journal(files);
            string Add(char key, char folder, int year)
            {
                string id = new string(key, 40);
                string parent = folders ? new string(folder, 40) : null;
                string path = folders ? dirs.GetFullFileName(new FolderStorageInfo
                    { FileId = id, FolderId = parent, StorageName = "folders" }, true) : files.GetFullFileName(id, true);
                File.WriteAllText(path, "data");
                log.Write(new EventMessage { Id = id, FolderId = parent, Type = EventType.FileSave,
                    Time = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
                return path;
            }
            string expired = Add('a', 'c', 2022);
            Add('b', 'd', 2022);
            string fresh = Add('b', 'd', 2024);
            string other = folders ? Add('a', 'e', 2024) : fresh;
            var cutoff = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if (folders) dirs.ClearTtl(cutoff);
            else files.ClearTtl(cutoff);
            Assert.False(File.Exists(expired));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(other));
            var rows = log.GetAll();
            Assert.All(rows, item => Assert.True(item.Time > cutoff));
            Assert.Contains(rows, item => item.Type == EventType.FileSave);
            Assert.Contains(rows, item => item.Type == EventType.FileDelete);
        }
        finally { Directory.Delete(root, true); }
    }
}
