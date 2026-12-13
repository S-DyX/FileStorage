using FileStorage.Core;
using FileStorage.Core.Entities;
using FileStorage.Core.Interfaces;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private static string Sharded(string root, string id) =>
        Path.Combine(root, id[..1], id[1..2], id[2..3], id[3..6], id);

    [Fact]
    public void VirtualIndexPreservesExactNamesAfterCompactionAndReuse()
    {
        var files = new FileStorageVirtual(0);
        const string upper = "ABCDEF0123456789ABCDEF0123456789ABCDEF01";
        string lower = upper.ToLowerInvariant();
        string root = Path.Combine("хранилище", "изображения");
        var expected = new List<string>
        {
            upper, lower, "a" + upper[1..], new string('0', 40), upper + ".zip", lower + ".ZIP",
            Sharded(root, upper), Sharded(root, lower) + ".zip", Path.Combine(root, upper),
            Path.Combine(root, "документ №1.pdf"), "abc", "", "🚀" + new string('c', 40)
        };
        for (int i = 0; i < 5000; i++)
            expected.Add(Sharded("images" + i % 3, i.ToString("X40")) + (i % 2 == 0 ? ".zip" : ""));
        foreach (var path in expected)
        {
            files.Add(path);
            files.Add(path);
            Assert.True(files.Exists(path));
        }
        Assert.Equal(expected, files.GetFileNames(-1, int.MaxValue));
        Assert.Empty(files.GetFileNames(123, -1));
        Assert.Empty(files.GetFileNames(int.MaxValue, 1));
        foreach (string prefix in new[] { "images1", Sharded(root, upper)[..^32], root, "images2", "images0" })
        {
            files.ReleaseDirectory(prefix);
            expected.RemoveAll(path => path.StartsWith(prefix, StringComparison.Ordinal));
            Assert.Equal(expected, files.GetFileNames(0, int.MaxValue));
        }
        for (int i = 0; i < 3000; i++)
        {
            var name = i.ToString("x40") + ".dat";
            expected.Add(name);
            files.Add(name);
        }
        var random = new Random(123);
        while (expected.Count > 0)
        {
            int position = random.Next(expected.Count);
            string path = expected[position];
            files.Release(path);
            files.Release(path);
            expected[position] = expected[^1];
            expected.RemoveAt(expected.Count - 1);
            Assert.Equal(expected.Count, files.GetCount());
            if (position < expected.Count)
            {
                Assert.True(files.Exists(expected[position]));
                Assert.Equal(expected[position], Assert.Single(files.GetFileNames(position, 1)));
            }
        }
        files.Add(upper);
        files.Drop();
        files.Add(lower);
        Assert.Equal(lower, Assert.Single(files.GetFileNames(0, 10)));
    }

    [Fact]
    public void VirtualIndexHandlesBucketCollisionsAndRegrowth()
    {
        var files = new FileStorageVirtual(1);
        // Все ключи попадают в одну цепочку при размере таблицы до 64.
        var keys = Enumerable.Range(0, 20000).Select(i => i.ToString("X40"))
            .Where(s => (StringComparer.Ordinal.GetHashCode(s) & 63) == 0).Take(64).ToArray();
        Assert.Equal(64, keys.Length);
        foreach (var key in keys)
            files.Add(key);
        foreach (var key in keys.Where((_, i) => i % 2 == 0))
            files.Release(key);
        var remaining = keys.Where((_, i) => i % 2 != 0).ToArray();
        Assert.All(remaining, key => Assert.True(files.Exists(key)));
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < 8192; i++)
                files.Add("path-" + i);
            for (int i = 0; i < 8192; i++)
                files.Release("path-" + i);
            Assert.Equal(remaining.OrderBy(x => x), files.GetFileNames(0, int.MaxValue).OrderBy(x => x));
        }
    }

    [Fact]
    public void JournalPreservesFolderMovesCaseSizeDatesAndPendingIdentity()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string upper = new string('F', 40);
        string lower = upper.ToLowerInvariant();
        string mixed = "A" + lower[1..];
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        EventMessage Item(string id, int tick, string folder = null, EventType type = EventType.FileSave) =>
            new() { Id = id, Time = start.AddTicks(tick), Size = (long)int.MaxValue + tick, Type = type, FolderId = folder };
        try
        {
            using (var log = new FileStorageLog(root))
            {
                log.Write(Item(upper, 1, "one"));
                Assert.True(log.IsExists(upper));
                log.Flush();
                log.Write(Item(upper, 2, "one", EventType.FileMoveDelete));
                log.Write(Item(upper, 4, "two"));
                log.Write(Item(lower, 3));
                log.Write(Item(mixed, 5));
                log.Write(Item("ключ;%\n", 6, "папка;1"));
                var previous = Item(upper, 0, "one");
                previous.Time = start.AddMonths(-1);
                log.Write(previous);
                log.Flush();
                var pending = Item(lower, 7);
                log.Write(pending);
                var snapshot = log.GetAll();
                Assert.Same(pending, snapshot.Single(x => x.Id == lower));
                log.Rewrite(snapshot, DateTime.UtcNow);
            }
            using var reopened = new FileStorageLog(root);
            Assert.Equal(6, reopened.GetAll().Count);
            Assert.Equal(start.AddTicks(4), reopened.GetDateById(upper));
            Assert.Equal(start.AddTicks(7), reopened.GetDateById(lower));
            var page = reopened.GetChangedIds(start.AddTicks(2), 3);
            Assert.Equal(new[] { "one", "two", "" }, page.Select(x => x.FolderId));
            Assert.Equal(EventType.FileMoveDelete, page[0].Type);
            Assert.Equal(mixed, page[2].Id);
            Assert.Equal((long)int.MaxValue + 5, page[2].Size);
            Assert.Equal(DateTimeKind.Utc, page[2].Time.Kind);
            Assert.Equal(2, reopened.GetChangesToIds(start.AddTicks(4)).Count);
            Assert.Equal("папка;1", reopened.GetChangedIds(start.AddTicks(6), 1).Single().FolderId);
            reopened.Write(Item(upper, 9));
            reopened.Flush();
            Assert.Equal(5, reopened.GetAll().Count);
            Assert.Equal(upper, Assert.Single(reopened.GetChangedIds(start.AddTicks(8), 3)).Id);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
