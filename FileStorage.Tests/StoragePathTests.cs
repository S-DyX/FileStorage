using FileStorage.Core;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Theory]
    [InlineData(0, 6, "abcdefg", "abcdef")]
    [InlineData(1, 6, "abcdefg", "bcdefg")]
    [InlineData(1, 6, "x", "")]
    [InlineData(2, 4, "Abcdef", "A/b/cd")]
    [InlineData(3, 6, "Abcdefg", "A/b/c/def")]
    [InlineData(3, 2, "Abcdefg", "")]
    [InlineData(3, 6, "abc", "")]
    [InlineData(3, 6, "Яé", "")]
    public void StoragePathPreservesDirectoryLayout(int depth, int elements, string id, string relative)
        => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root, elements, depth);
        var index = new FileStorageVirtual();
        using var files = new Core.FileStorage("files", settings, index, null);
        using var folders = new FolderStorage("folders", settings, index, null);
        var info = new FolderStorageInfo { FolderId = id, FileId = "FiLe" };
        var dir = depth <= 1 || id.Length <= depth
            ? ".fs-folders/f" + Convert.ToHexString(Encoding.UTF8.GetBytes(id))
            : string.Join("/", id.Take(depth)) + "/" + id[depth..];
        var expected = Path.Join(root, "files", relative.Replace('/', Path.DirectorySeparatorChar), id);
        var expectedFolder = Path.Join(root, "folders", dir.Replace('/', Path.DirectorySeparatorChar), info.FileId);
        Assert.Equal(expected, files.GetFullFileName(id));
        Assert.Equal(expectedFolder, folders.GetFullFileName(info));
        Assert.Equal(expected, files.GetFullFileName(id, true));
        Assert.Equal(expectedFolder, folders.GetFullFileName(info, true));
        Assert.True(Directory.Exists(Path.GetDirectoryName(expected)));
        Assert.True(Directory.Exists(Path.GetDirectoryName(expectedFolder)));
        files.Save(new byte[] { 1, 2 }, id);
        folders.Save(new byte[] { 3 }, info);
        Assert.True(files.Exists(id));
        Assert.True(folders.Exists(info));
        Assert.Equal(2, files.GetSize(id));
        Assert.Equal(1, folders.GetSize(info));
    });

    [Fact]
    public void StoragePathIndexedHitsAvoidManagedAllocations() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        var index = new FileStorageVirtual();
        using var files = new Core.FileStorage("files", settings, index, null);
        using var folders = new FolderStorage("folders", settings, index, null);
        var id = new string('a', 40);
        var info = new FolderStorageInfo { FolderId = "я", FileId = id };
        files.Save(new byte[] { 1 }, id);
        var archive = folders.GetFullFileName(info, true) + ".zip";
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            zip.CreateEntry(id);
        Assert.Equal(1, files.GetCount());
        Assert.Equal(1, folders.GetCount());
        int Hits()
        {
            int hits = 0;
            for (int i = 0; i < 2048; i++)
            {
                if (files.Exists(id)) hits++;
                if (folders.Exists(info)) hits++;
            }
            return hits;
        }
        Assert.Equal(4096, Hits());
        long start = GC.GetAllocatedBytesForCurrentThread();
        int hits = Hits();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(4096, hits);
        Assert.InRange(bytes, 0, 256);
    });

    [Fact]
    public void StoragePathLongAndEncodedKeysMatchIndex() => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root, depth: 1);
        var index = new FileStorageVirtual();
        using var folders = new FolderStorage("folders", settings, index, null);
        var info = new FolderStorageInfo { FolderId = new string('Ж', 80), FileId = new string('b', 500) };
        string expected = Path.Join(root, "folders", ".fs-folders", "f" + Convert.ToHexString(Encoding.UTF8.GetBytes(info.FolderId)));
        expected = Path.Join(expected, info.FileId);
        index.Add(expected + ".zip");
        Assert.True(folders.Exists(info));
        Assert.Equal(expected, folders.GetFullFileName(info));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StoragePathReadsCurrentLengthAndIndexesColdFiles(bool custom) => WithPublicationDirectory(root =>
    {
        var settings = new FileStorageSettings(root);
        IFileStorageVirtual index = custom ? DispatchProxy.Create<IFileStorageVirtual, ObservedStorage>() : new FileStorageVirtual();
        using var files = new Core.FileStorage("files", settings, index, null);
        const string id = "Abcdefg";
        var path = files.GetFullFileName(id);
        Assert.False(files.Exists(id));
        Assert.Equal(0, files.GetSize(id));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        File.WriteAllBytes(files.GetFullFileName(id, true), new byte[7]);
        Assert.Equal(7, files.GetSize(id));
        Assert.Equal(1, index.GetCount());
        File.WriteAllBytes(path, new byte[37]);
        Assert.Equal(37, files.GetSize(id));
        files.Delete(id);
        Assert.False(files.Exists(id));
        Assert.Equal(0, files.GetSize(id));
        using (var zip = ZipFile.Open(files.GetFullFileName(id, true) + ".zip", ZipArchiveMode.Create))
        using (var output = zip.CreateEntry(id).Open()) output.Write(new byte[5000]);
        Assert.Equal(5000, files.GetSize(id));
        Assert.True(files.Exists(id));
        Assert.Equal(1, index.GetCount());
    });
}
