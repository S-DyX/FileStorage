using FileStorage.Core;
using FileStorage.Core.Entities;
using FileStorage.Core.Interfaces;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public void CompactedRowsKeepFullSizeTypeAndEscapedFolders() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        var cutoff = DateTime.UtcNow.AddDays(-7);
        var items = new[] { long.MinValue, -1, 0, (1L << 61) - 1, 1L << 61, long.MaxValue, 42, 7 }
            .Select((size, i) => new EventMessage
            {
                Id = (i + 11).ToString("X40"), Time = cutoff.AddDays(1).AddTicks(i), Size = size,
                Type = i == 6 ? (EventType)8 : i == 7 ? (EventType)(-2) : EventType.FileSave,
                FolderId = "папка;%\n"
            }).ToArray();
        using (var store = new Core.FileStorage("data", settings, new FileStorageVirtual(), null))
        {
            var log = Journal(store);
            log.Write(new EventMessage { Id = "expired", Time = cutoff, Type = EventType.FileDelete });
            foreach (var item in items) log.Write(item);
            log.Flush();
        }
        using (var store = new Core.FileStorage("data", settings, new FileStorageVirtual(), null))
            store.ClearTtl(cutoff);
        using var reopened = new Core.FileStorage("data", settings, new FileStorageVirtual(), null);
        var rows = Journal(reopened).GetAll().ToDictionary(item => item.Id);
        Assert.Equal(items.Length, rows.Count);
        foreach (var item in items)
        {
            var row = rows[item.Id];
            Assert.Equal(item.Time, row.Time);
            Assert.Equal(item.Size, row.Size);
            Assert.Equal(item.Type, row.Type);
            Assert.Equal(item.FolderId, row.FolderId);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BulkCleanupIncludesArchivesLegacyNamesAndResaves(bool folders) => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        using var files = new Core.FileStorage("data", settings, new FileStorageVirtual(), null);
        using var dirs = new FolderStorage("dirs", settings, new FileStorageVirtual(), null);
        var log = folders ? Journal(dirs) : Journal(files);
        var folder = folders ? new string('b', 40) : null;
        var cutoff = DateTime.UtcNow.AddDays(-2);
        var expired = cutoff.AddDays(-45);
        string Id(int i) => i.ToString("x40");
        string PathFor(string id, string parent) => folders
            ? dirs.GetFullFileName(new FolderStorageInfo { FolderId = parent, FileId = id }, true)
            : files.GetFullFileName(id, true);
        void Record(string id, string parent, DateTime time) => log.Write(new EventMessage
        {
            Id = id, FolderId = parent, Type = EventType.FileSave, Time = time, Size = 1
        });
        for (int i = 0; i < 33000; i++) Record(Id(i), folder, expired);
        var zip = PathFor(Id(15), folder) + ".zip";
        var legacy = PathFor("legacy", folder);
        var kept = PathFor(Id(16), folder);
        var removed = PathFor(Id(17), folder);
        foreach (var path in new[] { zip, legacy, kept, removed }) File.WriteAllText(path, "x");
        Record("legacy", folder, expired);
        Record(Id(16), folder, DateTime.UtcNow);
        string other = null;
        if (folders)
        {
            var parent = new string('c', 40);
            other = PathFor(Id(17), parent);
            File.WriteAllText(other, "y");
            Record(Id(17), parent, DateTime.UtcNow);
        }
        log.Flush();
        if (folders) dirs.ClearTtl(cutoff);
        else files.ClearTtl(cutoff);
        Assert.False(File.Exists(zip));
        Assert.False(File.Exists(legacy));
        Assert.False(File.Exists(removed));
        Assert.True(File.Exists(kept));
        if (folders) Assert.True(File.Exists(other));
        Assert.Equal(3, log.GetAll().Count(row => row.Type == EventType.FileDelete));
    });
}
