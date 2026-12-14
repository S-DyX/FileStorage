using FileStorage.Core;
using FileStorage.Core.Interfaces;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public void StorageRootsAreIndependentAndListingDoesNotWriteEvents() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        var index = new FileStorageVirtual();
        using var a = new Core.FileStorage("data", settings, index, null);
        using var b = new Core.FileStorage("data2", settings, index, null);
        using var folders = new FolderStorage("folders", settings, index, null);
        var info = new FolderStorageInfo { FolderId = "a", FileId = "shared" };
        a.Save(new byte[] { 1 }, "x");
        b.Save(new byte[] { 2 }, "shared");
        folders.Save(new byte[] { 3 }, info);
        Assert.Equal(1, a.GetCount());
        Assert.Equal("x", Assert.Single(a.GetIds(0, 100)));
        Assert.Null(a.GetLogDateById("shared"));
        Assert.Equal(1, b.GetCount());
        Assert.Equal(1, folders.GetCount());
        Assert.Empty(a.GetIds(1L << 32, 10));
        Assert.Empty(a.GetIds(0, -1));
        a.Save(new byte[] { 4 }, "y");
        Assert.Equal(2, a.GetCount());
        Assert.Single(a.GetIds(1, int.MaxValue));
        a.Delete("x");
        Assert.Equal("y", Assert.Single(a.GetIds(0, 1)));
        index.Drop();
        Assert.Equal("shared", Assert.Single(b.GetIds(0, 2)));
        a.DeleteAll();
        Assert.Equal(0, a.GetCount());
        Assert.Equal(1, b.GetCount());
        Assert.Equal(1, folders.GetCount());
    });

    [Fact]
    public void StorageColdStartIncludesAllLevelsAndPreservesUploads() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        using var files = new Core.FileStorage("files", settings, new FileStorageVirtual(), null);
        var dir = Path.Combine(root, "files");
        Directory.CreateDirectory(Path.Combine(dir, "a", "b"));
        foreach (var path in new[] { "depth.config", "upload.tmp", "Log/ignore", "first", "a/second", "a/b/third.zip" })
            File.WriteAllText(Path.Combine(dir, path), "test");
        Parallel.For(0, 12, i => Assert.Equal(3, files.GetCount()));
        Assert.Equal(new[] { "first", "second", "third" }, files.GetIds(0, 10).OrderBy(x => x));
        Assert.True(File.Exists(Path.Combine(dir, "upload.tmp")));
        Assert.Null(files.GetLogDateById("first"));
        File.Delete(Path.Combine(dir, "first"));
        Assert.Equal(new[] { "second", "third" }, files.GetIds(0, 10).OrderBy(x => x));
        Assert.Equal(2, files.GetCount());
    });

    [Theory]
    [InlineData(0, "abcdefg", "abcdefh")]
    [InlineData(1, "ax", "bx")]
    [InlineData(3, "a", "b")]
    [InlineData(3, "abc", "xyz")]
    [InlineData(3, "abcde", "xyzab")]
    public void FolderIdentitySurvivesReopenAndRefresh(int depth, string left, string right) => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root, depth: depth);
        var a = new FolderStorageInfo { FolderId = left, FileId = "same" };
        var b = new FolderStorageInfo { FolderId = right, FileId = "same" };
        using (var files = new FolderStorage("dirs", settings, new FileStorageVirtual(), null))
        {
            files.Save(new byte[] { 1 }, a);
            var first = files.GetLogDateById(a);
            Assert.NotNull(first);
            Assert.Null(files.GetLogDateById(b));
            files.Save(new byte[] { 2 }, b);
            Assert.Equal(first, files.GetLogDateById(a));
            Assert.Equal(2, files.GetCount());
            Assert.Equal(new[] { "same", "same" }, files.GetIds(0, 10));
        }
        using var reopened = new FolderStorage("dirs", settings, new FileStorageVirtual(), null);
        Assert.Equal(2, reopened.GetCount());
        reopened.RefreshLog();
        Assert.NotNull(reopened.GetLogDateById(a));
        Assert.NotNull(reopened.GetLogDateById(b));
        Assert.Equal(1, File.ReadAllBytes(reopened.GetFullFileName(a))[0]);
        Assert.True(reopened.Delete(a));
        Assert.False(reopened.Exists(a));
        Assert.Equal(2, File.ReadAllBytes(reopened.GetFullFileName(b))[0]);
        Assert.Equal(1, reopened.GetCount());
    });

    [Fact]
    public void LegacyFolderOwnerIsPreserved() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        var a = new FolderStorageInfo { FolderId = "a", FileId = "old" };
        var b = new FolderStorageInfo { FolderId = "b", FileId = "old" };
        using var files = new FolderStorage("dirs", settings, new FileStorageVirtual(), null);
        var path = Path.Combine(root, "dirs", "old");
        File.WriteAllText(path, "old");
        Assert.Equal(path, files.GetFullFileName(a));
        Assert.Throws<IOException>(() => files.Save(new byte[] { 1 }, b));
        Assert.Throws<IOException>(() => files.Delete(b));
        Journal(files).Write(EventType.FileSave, "old", 3, "a");
        Assert.False(files.Exists(b));
        files.Save(new byte[] { 2 }, b);
        files.RefreshLog();
        Assert.Equal(path, files.GetFullFileName(a));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Equal(2, files.GetCount());
        Assert.True(files.Delete(b));
        Assert.False(files.Exists(b));
        Assert.Equal(path, files.GetFullFileName(a));
    });

    [Fact]
    public void LegacyDepthChangeRequiresKnownOwner() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root, depth: 3);
        var info = new FolderStorageInfo { FolderId = "abc", FileId = "old" };
        using var files = new FolderStorage("dirs", settings, new FileStorageVirtual(), null);
        var old = Path.Combine(root, "dirs", "old");
        File.WriteAllText(old, "legacy");
        Assert.Throws<IOException>(() => files.ChangeDepthDirectory(3, 2));
        Assert.Equal(old, files.GetFullFileName(info));
        Journal(files).Write(EventType.FileSave, "old", 6, "abc");
        files.ChangeDepthDirectory(3, 2);
        Assert.Equal("legacy", File.ReadAllText(files.GetFullFileName(info)));
        Assert.Equal(1, files.GetCount());
    });

    [Fact]
    public void FolderDepthChangeRetainsSeparateShortIds() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root, depth: 2);
        var a = new FolderStorageInfo { FolderId = "abc", FileId = "x" };
        var b = new FolderStorageInfo { FolderId = "xyz", FileId = "x" };
        using (var files = new FolderStorage("dirs", settings, new FileStorageVirtual(), null))
        {
            files.Save(new byte[] { 1 }, a);
            files.Save(new byte[] { 2 }, b);
            Assert.Equal(2, files.GetCount());
            files.ChangeDepthDirectory(2, 4);
            Assert.Equal(2, files.GetCount());
        }
        using var reopened = new FolderStorage("dirs", settings, new FileStorageVirtual(), null);
        Assert.Equal(1, File.ReadAllBytes(reopened.GetFullFileName(a))[0]);
        Assert.Equal(2, File.ReadAllBytes(reopened.GetFullFileName(b))[0]);
        reopened.ChangeDepthDirectory(4, 2);
        Assert.Equal(2, reopened.GetCount());
        Assert.Equal(1, File.ReadAllBytes(reopened.GetFullFileName(a))[0]);
    });

    [Fact]
    public void FolderRefreshRebuildsMissingJournalWithSeparateDates() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        var a = new FolderStorageInfo { FolderId = "a", FileId = "x" };
        var b = new FolderStorageInfo { FolderId = "different", FileId = "x" };
        using var files = new FolderStorage("dirs", settings, new FileStorageVirtual(), null);
        var first = files.GetFullFileName(a, true);
        var second = files.GetFullFileName(b, true);
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        File.SetCreationTimeUtc(first, DateTime.UtcNow.AddDays(-2));
        files.RefreshLog();
        Assert.Equal(File.GetCreationTimeUtc(first), files.GetLogDateById(a));
        Assert.Equal(File.GetCreationTimeUtc(second), files.GetLogDateById(b));
        Assert.Equal(2, files.GetCount());
    });
}
