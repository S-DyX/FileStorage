using FileStorage.Core.Entities;
using FileStorage.Core.Interfaces;
using System.Reflection;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    // Останавливаем именно фоновый писатель. Не полагаемся на скорость диска.
    private static void DuringCheckpoint(FileStorageLog log, Action change)
    {
        var gate = (SemaphoreSlim)typeof(FileStorageLog).GetField("SnapshotSlots",
            BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        int acquired = 0;
        try
        {
            for (; acquired < 2; acquired++) Assert.True(gate.Wait(TimeSpan.FromSeconds(10)));
            var maintain = typeof(FileStorageLog).GetMethod("Maintain", Private);
            Task Current() => (Task)typeof(FileStorageLog).GetField("_snapshotTask", Private).GetValue(log);
            maintain.Invoke(log, null);
            var pending = Current();
            Assert.False(pending.IsCompleted);
            change();
            maintain.Invoke(log, null);
            Assert.Same(pending, Current());
        }
        finally
        {
            if (acquired > 0) gate.Release(acquired);
        }
    }

    [Fact]
    public void BackgroundSnapshotPreservesOriginalRowsAndReplaysConcurrentChanges() => WithPublicationDirectory(root =>
    {
        var original = Path.Combine(root, "original");
        var live = Path.Combine(root, "live");
        var id = new string('a', 40);
        var before = new DateTime(2024, 3, 10, 0, 0, 0, DateTimeKind.Utc);
        using (var log = new FileStorageLog(live))
        {
            void Write(string key, string folder, int size) => log.Write(new EventMessage
            {
                Id = key, FolderId = folder, Size = size, Time = before.AddTicks(size), Type = EventType.FileSave
            });
            Write(id, "a", 1);
            Write(id, "b", 2);
            Write("legacy", null, 3);
            log.Flush();
            Assert.Equal(3, log.GetAll().Count);
            var path = Assert.Single(Directory.GetFiles(live, "*.log", SearchOption.AllDirectories));
            var copy = Path.Combine(original, Path.GetRelativePath(live, path));
            Directory.CreateDirectory(Path.GetDirectoryName(copy));
            File.Copy(path, copy);
            DuringCheckpoint(log, () =>
            {
                Write(id, "a", 4);
                Write(id, "a", 5);
                Write("legacy", null, 6);
                for (int i = 0; i < 5000; i++) Write(i.ToString("x40"), null, i);
                log.Flush();
                Assert.Equal(5003, log.GetAll().Count);
            });
        }
        File.Copy(SnapshotFile(live), SnapshotFile(original));
        using (var frozen = new FileStorageLog(original))
        {
            var rows = frozen.GetAll();
            Assert.Equal(new long[] { 1, 2, 3 }, rows.Select(x => x.Size).OrderBy(x => x));
            Assert.Equal(3, frozen.GetLast().Size);
            Assert.False((bool)typeof(FileStorageLog).GetField("_snapshotNeeded", Private).GetValue(frozen));
        }
        using var reopened = new FileStorageLog(live);
        var latest = reopened.GetAll();
        Assert.Equal(5003, latest.Count);
        Assert.Equal(5, latest.Single(x => x.FolderId == "a").Size);
        Assert.Equal(2, latest.Single(x => x.FolderId == "b").Size);
        Assert.Equal(6, latest.Single(x => x.Id == "legacy").Size);
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    [Fact]
    public void ExternalReplacementCannotPublishAnUnrelatedSnapshot() => WithPublicationDirectory(root =>
    {
        using (var log = new FileStorageLog(root))
        {
            log.Write(EventType.FileSave, "old", 1, null);
            log.Flush();
            Assert.True(log.IsExists("old"));
            var path = Assert.Single(Directory.GetFiles(root, "*.log", SearchOption.AllDirectories));
            DuringCheckpoint(log, () => File.WriteAllText(path,
                $"{DateTime.UtcNow:O};replacement-with-a-longer-name;;1;999\n"));
        }
        using var reopened = new FileStorageLog(root);
        Assert.Equal("replacement-with-a-longer-name", Assert.Single(reopened.GetAll()).Id);
    });

    [Fact]
    public void RewriteInvalidatesQueuedSnapshot() => WithPublicationDirectory(root =>
    {
        using (var log = new FileStorageLog(root))
        {
            log.Write(EventType.FileSave, "old", 1, null);
            log.Flush();
            Assert.True(log.IsExists("old"));
            DuringCheckpoint(log, () => log.Rewrite(new List<EventMessage>
            {
                new() { Id = "new", Type = EventType.FileSave, Time = DateTime.UtcNow, Size = 100 }
            }, DateTime.UtcNow));
        }
        Assert.False(File.Exists(SnapshotFile(root)));
        using var reopened = new FileStorageLog(root);
        Assert.Equal("new", Assert.Single(reopened.GetAll()).Id);
    });

    [Fact]
    public void DamagedSnapshotPagesAreReusedWithoutOldValuesOrDuplicateKeys() => WithPublicationDirectory(root =>
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "Log", "202401")).FullName;
        var file = Path.Combine(dir, "202401.log");
        using (var output = new StreamWriter(file))
        {
            for (int i = 0; i < 80000; i++)
                output.WriteLine($"2024-01-01T00:00:00.0000000Z;{i:x40};;1;1");
            for (int i = 0; i < 80000; i += 13)
                output.WriteLine($"2024-01-02T00:00:00.0000000Z;{i:x40};;3;2");
            output.WriteLine("2024-02-01T00:00:00Z;legacy;1;77");
        }
        using (var log = new FileStorageLog(root)) Assert.True(log.IsExists("legacy"));
        var bytes = File.ReadAllBytes(SnapshotFile(root));
        bytes[0] ^= 1;
        File.WriteAllBytes(SnapshotFile(root), bytes);
        using (var log = new FileStorageLog(root))
        {
            var rows = log.GetAll().ToDictionary(x => x.Id);
            Assert.Equal(80001, rows.Count);
            for (int i = 0; i < 80000; i++)
                Assert.Equal(i % 13 == 0 ? EventType.FileDelete : EventType.FileSave, rows[i.ToString("x40")].Type);
            Assert.Equal(77, log.GetLast().Size);
        }
        using var repaired = new FileStorageLog(root);
        Assert.Equal(80001, repaired.GetAll().Count);
        Assert.False((bool)typeof(FileStorageLog).GetField("_snapshotNeeded", Private).GetValue(repaired));
    });
}
