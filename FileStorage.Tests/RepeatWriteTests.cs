using FileStorage.Core;
using FileStorage.Core.Helpers;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RepeatWriteChecksUnsampledBytesAndAdvancesStream(bool folder, bool asyncIO) => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        var index = new FileStorageVirtual();
        using var plain = new Core.FileStorage("plain", settings, index, null);
        using var dirs = new FolderStorage("dirs", settings, index, null);
        var info = new FolderStorageInfo { FolderId = "a", FileId = "file" };
        var id = info.FileId;
        var data = new byte[2 * 1024 * 1024 + 19];
        new Random(31).NextBytes(data);
        var path = folder ? dirs.GetFullFileName(info) : plain.GetFullFileName(id);
        var log = folder ? Journal(dirs) : Journal(plain);
        async Task SaveArray()
        {
            if (asyncIO)
            {
                if (folder) await dirs.SaveAsync(data, info);
                else await plain.SaveAsync(data, id);
            }
            else if (folder) dirs.Save(data, info);
            else plain.Save(data, id);
        }

        async Task SaveInput(bool visible)
        {
            var padded = new byte[data.Length + 63];
            data.CopyTo(padded, 63);
            using var stream = new MemoryStream(padded, 11, padded.Length - 11, false, visible);
            stream.Position = 52;
            var result = asyncIO
                ? (folder ? await dirs.SaveStreamAsync(stream, info) : await plain.SaveStreamAsync(stream, id))
                : (folder ? dirs.SaveStream(stream, info) : plain.SaveStream(stream, id));
            Assert.Equal(data.Length, result.Length);
            Assert.Equal(stream.Length, stream.Position);
            Assert.True(stream.CanRead);
        }

        await SaveArray();
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var original = File.GetLastWriteTimeUtc(path);
        await SaveArray();
        await SaveInput(true);
        await SaveInput(false);
        Assert.Equal(original, File.GetLastWriteTimeUtc(path));
        data[310001] ^= 1;
        await SaveInput(false);
        Assert.Equal(data, File.ReadAllBytes(path));
        data[731011] ^= 1;
        await SaveArray();
        Assert.Equal(data, File.ReadAllBytes(path));
        log.Flush();
        Assert.Equal(3, Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories).Sum(p => File.ReadLines(p).Count()));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    private sealed class CheckedReads : MemoryStream
    {
        private readonly string _root;
        private readonly CancellationTokenSource _cancel;
        internal CheckedReads(byte[] bytes, string root, CancellationTokenSource cancel = null) : base(bytes)
            => (_root, _cancel) = (root, cancel);
        public override ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken token = default)
        {
            Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
            token.ThrowIfCancellationRequested();
            var n = base.Read(target.Span[..Math.Min(4093, target.Length)]);
            _cancel?.Cancel();
            return new ValueTask<int>(n);
        }
    }

    [Fact]
    public Task RepeatWriteShortReadsAndCancellationBeforeStaging() => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        using var storage = new Core.FileStorage("plain", settings, new FileStorageVirtual(), null);
        const string id = "target";
        var data = new byte[65539];
        storage.Save(data, id);
        using var input = new CheckedReads(data, root);
        await storage.SaveAsync(input, id);
        Assert.Equal(input.Length, input.Position);
        using var cts = new CancellationTokenSource();
        using var cancelled = new CheckedReads(data, root, cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.SaveAsync(cancelled, id, cts.Token));
        Assert.Equal(data, File.ReadAllBytes(storage.GetFullFileName(id)));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    [Fact]
    public Task RepeatWritePreservesOldFileOnStreamFailure() => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        using var storage = new Core.FileStorage("plain", settings, new FileStorageVirtual(), null);
        var data = new byte[65539];
        storage.Save(data, "target");
        using var input = new BrokenCopy(data.Length);
        Assert.Throws<IOException>(() => storage.Save(input, "target"));
        Assert.Equal(data, File.ReadAllBytes(storage.GetFullFileName("target")));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
        using var empty = new MemoryStream();
        Assert.Equal(0, storage.SaveStream(empty, "target").Length);
        await storage.SaveAsync(Array.Empty<byte>(), "target");
        Assert.Empty(File.ReadAllBytes(storage.GetFullFileName("target")));
    });

    private sealed class BrokenCopy : MemoryStream
    {
        internal BrokenCopy(int length) : base(Enumerable.Repeat((byte)1, length).ToArray()) { }
        public override void CopyTo(Stream destination, int bufferSize)
        {
            destination.WriteByte(1);
            throw new IOException("injected partial write");
        }
    }

    [Fact]
    public void RepeatWriteStagedComparisonChecksBetweenProbes() => WithPublicationDirectory(root =>
    {
        var a = Path.Combine(root, "first");
        var b = Path.Combine(root, "second");
        var bytes = new byte[1048583];
        File.WriteAllBytes(a, bytes);
        File.WriteAllBytes(b, bytes);
        Assert.True(StreamHelper.FilesAreEqual(a, b));
        foreach (var position in new[] { 0, 330003, bytes.Length / 2, bytes.Length - 1 })
        {
            bytes[position] = 1;
            File.WriteAllBytes(b, bytes);
            Assert.False(StreamHelper.FilesAreEqual(a, b));
            bytes[position] = 0;
        }
    });
}
