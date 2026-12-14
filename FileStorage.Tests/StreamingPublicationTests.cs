using FileStorage.Core;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LargeStreamReplacesOnlyChangedContent(bool folder) => WithUploadRoot(async root =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        var index = new FileStorageVirtual();
        using var files = new Core.FileStorage("docs", settings, index, new Logger());
        using var folders = new FolderStorage("dirs", settings, index, new Logger());
        string id = new string('a', 40);
        var info = new FolderStorageInfo { FileId = id, FolderId = new string('b', 40) };
        var data = new byte[2 * 1024 * 1024 + 17];
        new Random(25).NextBytes(data);
        int moves = 0;
        using var listener = ObserveWindows("handle_moves", () => Interlocked.Increment(ref moves));
        void Save()
        {
            using var input = new MemoryStream(data);
            if (folder) folders.Save(input, info);
            else files.Save(input, id);
        }
        Save();
        Save();
        Assert.Equal(1, moves);
        data[^1] ^= 1;
        using var stream = new MemoryStream(data);
        if (folder) await folders.SaveAsync(stream, info);
        else await files.SaveAsync(stream, id);
        Assert.Equal(2, moves);
        var target = folder ? folders.GetFullFileName(info) : files.GetFullFileName(id);
        Assert.True(data.SequenceEqual(File.ReadAllBytes(target)));
        if (!folder)
        {
            var hash = files.SaveAsHash(new MemoryStream(data));
            Assert.Equal(hash.StorageId, (await files.SaveAsHashAsync(new MemoryStream(data))).StorageId);
            Assert.Equal(3, moves);
        }
    });

    [Fact]
    public Task StreamCompressionClosesWriterBeforeMovingArchive() => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        settings.Compression.CompressUnknown = true;
        var id = new string('a', 40);
        using var files = new Core.FileStorage("docs", settings, new FileStorageVirtual(), new Logger());
        var data = new byte[131072];
        files.Save(new MemoryStream(data), id);
        var target = files.GetFullFileName(id);
        Assert.True(File.Exists(target + ".zip"));
        data[^1] = 1;
        await files.SaveAsync(new MemoryStream(data), id);
        Assert.False(File.Exists(target));
        using var archive = System.IO.Compression.ZipFile.OpenRead(target + ".zip");
        using var input = Assert.Single(archive.Entries).Open();
        using var bytes = new MemoryStream();
        await input.CopyToAsync(bytes);
        Assert.True(data.SequenceEqual(bytes.ToArray()));
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    [Fact]
    public Task HttpFailedFinalBlockCanBeRetriedAcrossRestarts() => WithUploadRoot(async root =>
    {
        var prefix = new byte[1048576];
        new Random(25).NextBytes(prefix);
        byte[] tail = { 7, 8, 9 };
        var storage = System.Reflection.DispatchProxy.Create<IFileStorageVirtual, ObservedStorage>();
        ((ObservedStorage)storage).FailMove = true;
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', prefix));
            Assert.Equal(500, await Block(http, 'a', tail, true, prefix));
            var part = Assert.Single(Directory.GetFiles(Stage(root), "*.part"));
            Assert.True(prefix.SequenceEqual(File.ReadAllBytes(part)));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.done"));
        }, root, storage);
        int moves = 0;
        using var listener = ObserveWindows("handle_moves", () => Interlocked.Increment(ref moves));
        for (int i = 0; i < 2; i++)
            await WithHttp(async endpoint =>
            {
                using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
                Assert.Equal(200, await Block(http, 'a', tail, true, prefix));
                Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
                using var output = new MemoryStream();
                await new FileStorageRestService(endpoint).WriteToStreamAsync(new string('a', 40), null, output);
                Assert.True(prefix.Concat(tail).SequenceEqual(output.ToArray()));
            }, root);
        if (OperatingSystem.IsWindows()) Assert.Equal(1, moves);
    });
}
