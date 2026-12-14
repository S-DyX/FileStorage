using FileStorage.Core.Entities;
using FileStorage.Core.Interfaces;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private static string SnapshotFile(string root) => Path.Combine(root, "Log", "index.snapshot");

    private static void SeedSnapshot(string root)
    {
        using var log = new FileStorageLog(root);
        log.Write(EventType.FileSave, "seed", 7, null);
        log.Flush();
        Assert.True(log.IsExists("seed"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidSnapshotRebuildsFromJournalAndPreservesPendingRows(bool truncate) =>
        WithPublicationDirectory(root =>
        {
            SeedSnapshot(root);
            string cache = SnapshotFile(root);
            var bytes = File.ReadAllBytes(cache);
            if (truncate) Array.Resize(ref bytes, 19);
            else bytes[bytes.Length / 2] ^= 0x80;
            File.WriteAllBytes(cache, bytes);
            using (var log = new FileStorageLog(root))
            {
                log.Write(EventType.FileSave, "pending", 8, null);
                Assert.Equal(2, log.GetAll().Count);
                Assert.Equal("pending", log.GetLast().Id);
            }
            Assert.False(bytes.SequenceEqual(File.ReadAllBytes(cache)));
            using var reopened = new FileStorageLog(root);
            Assert.Equal(2, reopened.GetAll().Count);
            Assert.Equal("pending", reopened.GetLast().Id);
        });

    [Fact]
    public void SnapshotPreservesGroupsOrderingAndIncrementalDeletes() => WithPublicationDirectory(root =>
    {
        string id = new string('A', 40);
        var date = new DateTime(2023, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        using (var log = new FileStorageLog(root))
        {
            void Write(string key, string folder, int days, long size) => log.Write(new EventMessage
            {
                Id = key, FolderId = folder, Type = EventType.FileSave,
                Size = size, Time = date.AddDays(days)
            });
            Write(id, "a", 0, 42);
            Write(id, "b;三", 1, long.MaxValue);
            Write(id.ToLowerInvariant(), null, 2, -1);
            Write("legacy;\n%", null, 45, 99);
            Write(id, "a", 3, 43);
            log.Flush();
            Assert.Equal(4, log.GetAll().Count);
        }
        var original = File.ReadAllBytes(SnapshotFile(root));
        using (var log = new FileStorageLog(root))
        {
            Assert.Equal(date.AddDays(3), log.GetLast().Time);
            var page = log.GetChangedIds(date.AddDays(-1), 10);
            Assert.Equal(new long[] { long.MaxValue, -1, 43, 99 }, page.Select(x => x.Size));
            Assert.Equal("b;三", page[0].FolderId);
            Assert.Equal("legacy;\n%", page[3].Id);
            log.Write(new EventMessage { Id = id, FolderId = "a", Type = EventType.FileDelete, Time = date.AddDays(4) });
        }
        Assert.Equal(original, File.ReadAllBytes(SnapshotFile(root)));
        string mark = Assert.Single(Directory.GetFiles(root, "*.append", SearchOption.AllDirectories));
        File.WriteAllText(mark, "broken");
        using var reloaded = new FileStorageLog(root);
        Assert.Equal(EventType.FileDelete, reloaded.GetLast().Type);
        Assert.Equal(4, reloaded.GetAll().Count);
        Assert.Equal(long.MaxValue, reloaded.GetAll().Single(x => x.FolderId == "b;三").Size);
    });

    [Fact]
    public void SnapshotRejectsReplacedOrTruncatedLog() => WithPublicationDirectory(root =>
    {
        SeedSnapshot(root);
        string file = Assert.Single(Directory.GetFiles(root, "*.log", SearchOption.AllDirectories));
        File.WriteAllText(file, $"{DateTime.UtcNow:O};replacement-longer-than-original;;1;42\n");
        using (var log = new FileStorageLog(root))
            Assert.Equal("replacement-longer-than-original", Assert.Single(log.GetAll()).Id);
        File.WriteAllText(file, "2024-01-01T00:00:00Z;x;1\n");
        using (var log = new FileStorageLog(root)) Assert.Equal("x", Assert.Single(log.GetAll()).Id);
        File.Delete(file);
        using var empty = new FileStorageLog(root);
        Assert.Empty(empty.GetAll());
    });

    [Fact]
    public void SnapshotHandlesPartialTailNewMonthAndEarlierChanges() => WithPublicationDirectory(root =>
    {
        string Month(string name) => Path.Combine(Directory.CreateDirectory(
            Path.Combine(root, "Log", name)).FullName, name + ".log");
        var first = Month("202401");
        File.WriteAllText(first, "2024-01-01T00:00:00Z;first;1\n");
        using (var log = new FileStorageLog(root)) Assert.True(log.IsExists("first"));
        File.AppendAllText(first, "2024-01-02T00:00:00Z;partial;1");
        using (var log = new FileStorageLog(root)) Assert.False(log.IsExists("partial"));
        File.AppendAllText(first, "\n");
        File.WriteAllText(Month("202402"), "2024-02-01T00:00:00Z;next;1\n");
        using (var log = new FileStorageLog(root)) Assert.Equal("next", log.GetLast().Id);
        File.AppendAllText(first, "2024-01-03T00:00:00Z;earlier;1\n");
        using var reopened = new FileStorageLog(root);
        Assert.Equal(4, reopened.GetAll().Count);
        Assert.Equal("next", reopened.GetLast().Id);
    });

    [Fact]
    public void UnwritableSnapshotDoesNotPreventFlush() => WithPublicationDirectory(root =>
    {
        Directory.CreateDirectory(SnapshotFile(root));
        SeedSnapshot(root);
        using var log = new FileStorageLog(root);
        Assert.True(log.IsExists("seed"));
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    });
}
