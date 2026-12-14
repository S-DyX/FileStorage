using FileStorage.Core;
using FileStorage.Core.Interfaces;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public void RefreshReconcilesWarmIndexAndRepairsMissingLog() => WithPublicationDirectory(root =>
    {
        using var store = new Core.FileStorage("data", new FileStorageSettings(root), new FileStorageVirtual(), null);
        string first = store.GetFullFileName("first", true);
        string second = store.GetFullFileName("second", true);
        File.WriteAllText(first, "one");
        File.WriteAllText(first + ".tmp", "partial");
        File.WriteAllText(Path.Combine(root, "data", "Log", "backup.old"), "old");
        store.RefreshLog();
        Assert.Equal(1, store.GetCount());
        string log = Assert.Single(Directory.GetFiles(root, "*.log", SearchOption.AllDirectories));
        store.RefreshLog();
        Assert.Single(File.ReadLines(log));
        File.AppendAllText(first, " more");
        store.RefreshLog();
        Assert.Equal(8, Assert.Single(Journal(store).GetAll()).Size);
        Assert.Equal(2, File.ReadLines(log).Count());
        File.Delete(first);
        File.WriteAllText(second, "two");
        store.RefreshLog();
        Assert.Equal(1, store.GetCount());
        Assert.Equal("second", Assert.Single(store.GetIds(0, 10)));
        File.Delete(log);
        store.RefreshLog();
        Assert.Equal("second", Assert.Single(Journal(store).GetAll()).Id);
        Assert.Single(File.ReadLines(log));
    });

    [Fact]
    public void RefreshWithConcurrentChangesKeepsIndexConsistent() => WithPublicationDirectory(root =>
    {
        using var store = new Core.FileStorage("data", new FileStorageSettings(root), new FileStorageVirtual(), null);
        for (int i = 0; i < 1100; i++)
            File.WriteAllText(store.GetFullFileName(i.ToString("x40"), true), "x");
        Assert.Equal(1100, store.GetCount());
        Parallel.Invoke(store.RefreshLog, () =>
        {
            for (int i = 0; i < 60; i++)
            {
                store.Delete(i.ToString("x40"));
                store.Save(new byte[] { 1 }, (1100 + i).ToString("x40"));
            }
        });
        Assert.Equal(1100, store.GetCount());
        var ids = store.GetIds(0, 1200).ToHashSet();
        Assert.Equal(1100, ids.Count);
        for (int i = 60; i < 1160; i++)
            Assert.Contains(i.ToString("x40"), ids);
    });

    [Fact]
    public void RefreshRestoresFileAfterDeletionEvent() => WithPublicationDirectory(root =>
    {
        using var store = new Core.FileStorage("data", new FileStorageSettings(root), new FileStorageVirtual(), null);
        store.Save(new byte[] { 1 }, "item");
        Assert.True(store.Delete("item"));
        File.WriteAllText(store.GetFullFileName("item", true), "x");
        store.RefreshLog();
        store.RefreshLog();
        Assert.Equal(EventType.FileSave, Assert.Single(Journal(store).GetAll()).Type);
        Assert.Equal(1, store.GetCount());
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FreshHistorySkipsRewriteButStillChecksDisk(bool warm) => WithPublicationDirectory(root =>
    {
        using var store = new Core.FileStorage("data", new FileStorageSettings(root), new FileStorageVirtual(), null);
        var cutoff = DateTime.UtcNow.AddDays(-1);
        string kept = store.GetFullFileName("kept", true);
        string orphan = store.GetFullFileName("orphan", true);
        foreach (string file in new[] { kept, orphan })
        {
            File.WriteAllText(file, "x");
            File.SetLastWriteTimeUtc(file, cutoff.AddDays(-1));
            File.SetCreationTimeUtc(file, cutoff.AddDays(-1));
        }
        Journal(store).Write(EventType.FileSave, "kept", 1, null);
        Journal(store).Flush();
        if (warm) Assert.NotNull(store.GetLogDateById("kept"));
        store.ClearTtl(cutoff);
        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(orphan));
        Assert.Empty(Directory.GetFiles(root, "*.old", SearchOption.AllDirectories));
    });

    [Fact]
    public void ColdCleanupChecksUtcTimestampAcrossBufferBoundary() => WithPublicationDirectory(root =>
    {
        using var store = new Core.FileStorage("data", new FileStorageSettings(root), new FileStorageVirtual(), null);
        string file = store.GetFullFileName("expired", true);
        File.WriteAllText(file, "x");
        var cutoff = DateTime.UtcNow.AddDays(-1);
        string directory = Directory.CreateDirectory(Path.Combine(root, "data", "Log", "202401")).FullName;
        string fresh = $"{DateTime.UtcNow:O};fresh;;1;1\n";
        string prefix = fresh.Replace("fresh", new string('a', 65536 - 10 - fresh.Length + 5));
        File.WriteAllText(Path.Combine(directory, "202401.log"), prefix + $"{cutoff:O};expired;;1;1\n");
        store.ClearTtl(cutoff);
        Assert.False(File.Exists(file));
        Assert.Contains(Journal(store).GetAll(), item => item.Id == "expired" && item.Type == EventType.FileDelete);
    });
}
