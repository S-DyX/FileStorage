using FileStorage.Core;
using System.Reflection;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public Task PathUploadsWithCollidingHashesRemainIndependent() => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        using var store = new Core.FileStorage("docs", settings, new FileStorageVirtual(), null);
        const string id = "shared";
        string target = store.GetFullFileName(id, true);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string Temporary(string session) => target + "_" + session + ".tmp";
        int Bucket(string session) => comparer.GetHashCode(Temporary(session)) & 255;
        var ids = Enumerable.Range(0, 257).Select(i => i.ToString()).GroupBy(Bucket)
            .First(g => g.Count() > 1).Take(2).ToArray();
        using var blocked = HoldUpload(Temporary(ids[0]));
        await Task.Run(() => store.SaveToFile(new Core.Contracts.SaveFileRequest
        {
            Id = id, SessionId = ids[1], Bytes = new byte[] { 32 }, Close = true
        })).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 32 }, File.ReadAllBytes(target));
    });

    public class PausePublication : DispatchProxy
    {
        private readonly FileStorageVirtual _inner = new();
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object Invoke(MethodInfo method, object[] args)
        {
            if (method.Name == nameof(IFileStorageVirtual.Move) && Started.TrySetResult(true))
                if (!Resume.Task.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return method.Invoke(_inner, args);
        }
    }

    [Fact]
    public Task PathQueueCancellationDoesNotAffectOtherPaths() => WithUploadRoot(async root =>
    {
        var index = DispatchProxy.Create<IFileStorageVirtual, PausePublication>();
        var pause = (PausePublication)index;
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        using var store = new Core.FileStorage("docs", settings, index, null);
        var first = Task.Run(() => store.Save(new byte[] { 1 }, "first"));
        try
        {
            await pause.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancel = new CancellationTokenSource();
            var waiter = store.SaveAsync(new byte[] { 2 }, "first", cancel.Token);
            Assert.False(waiter.IsCompleted);
            await store.SaveAsync(new byte[] { 3 }, "other").WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            Assert.False(first.IsCompleted);
        }
        finally { pause.Resume.TrySetResult(true); await first; }
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(store.GetFullFileName("first")));
        await store.SaveAsync(new byte[] { 4 }, "first").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(store.GetFullFileName("first")));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PathOppositeMovesAreOrdered(bool folder) => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        var index = new FileStorageVirtual();
        using var files = new Core.FileStorage("files", settings, index, null);
        using var dirs = new FolderStorage("folders", settings, index, null);
        var a = new FolderStorageInfo { FolderId = "one", FileId = "file" };
        var b = new FolderStorageInfo { FolderId = "two", FileId = "file" };
        byte[] data = { 11, 12, 13 };
        if (folder) dirs.Save(data, a); else files.Save(data, "one");
        Assert.Equal(1, folder ? dirs.GetCount() : files.GetCount());
        void Move(bool reverse)
        {
            if (folder) dirs.Move(reverse ? b : a, reverse ? a : b);
            else files.Move(reverse ? "two" : "one", reverse ? "one" : "two");
        }
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (int j = 0; j < 30; j++) Move((i + j) % 2 == 0);
        }))).WaitAsync(TimeSpan.FromSeconds(20));
        var paths = folder ? new[] { dirs.GetFullFileName(a), dirs.GetFullFileName(b) }
                           : new[] { files.GetFullFileName("one"), files.GetFullFileName("two") };
        var path = Assert.Single(paths.Where(File.Exists));
        Assert.Equal(data, File.ReadAllBytes(path));
        Assert.Equal(path, Assert.Single(index.GetFileNames(0, 10)));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PathMixedWritesKeepOneVersionAndMatchingIndex(bool folder) => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = true;
        settings.Compression.CompressUnknown = true;
        var index = new FileStorageVirtual();
        using var files = new Core.FileStorage("files", settings, index, null);
        using var dirs = new FolderStorage("folders", settings, index, null);
        var a = new FolderStorageInfo { FolderId = "p", FileId = "abcdef01" };
        var b = new FolderStorageInfo { FolderId = "p", FileId = "abcdef02" };
        var compressed = new byte[131072];
        var plain = new byte[131072];
        new Random(32).NextBytes(plain);
        Assert.Equal(0, folder ? dirs.GetCount() : files.GetCount());
        await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            for (int i = 0; i < 16; i++)
            {
                var item = (i + w) % 2 == 0 ? a : b;
                switch ((i + w) % 5)
                {
                    case 0:
                        if (folder) dirs.Delete(item); else files.Delete(item.FileId);
                        break;
                    case 1:
                        var dest = item == a ? b : a;
                        if (folder) dirs.Move(item, dest); else files.Move(item.FileId, dest.FileId);
                        break;
                    case 2:
                        if (folder) dirs.Save(plain, item); else files.Save(plain, item.FileId);
                        break;
                    default:
                        if (folder) await dirs.SaveAsync(compressed, item); else await files.SaveAsync(compressed, item.FileId);
                        break;
                }
            }
        }))).WaitAsync(TimeSpan.FromSeconds(30));
        var disk = new List<string>();
        foreach (var item in new[] { a, b })
        {
            var path = folder ? dirs.GetFullFileName(item) : files.GetFullFileName(item.FileId);
            Assert.False(File.Exists(path) && File.Exists(path + ".zip"));
            if (File.Exists(path) || File.Exists(path + ".zip"))
            {
                disk.Add(File.Exists(path) ? path : path + ".zip");
                using var result = new MemoryStream();
                if (folder) await dirs.CopyToAsync(item, result); else await files.CopyToAsync(item.FileId, result);
                Assert.Equal(File.Exists(path) ? plain : compressed, result.ToArray());
            }
        }
        Assert.Equal(disk.OrderBy(p => p), index.GetFileNames(0, 100).OrderBy(p => p));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    [Fact]
    public Task PathAppendDoesNotLoseParallelBlocks() => WithUploadRoot(async root =>
    {
        var settings = new FileStorageSettings(root);
        using var files = new Core.FileStorage("files", settings, new FileStorageVirtual(), null);
        var jobs = Enumerable.Range(0, 64).Select(i => Task.Run(async () =>
        {
            var block = Enumerable.Repeat((byte)i, 256).ToArray();
            if ((i & 1) == 0) files.Append(block, "file");
            else await files.AppendAsync(block, "file");
        }));
        await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(20));
        var blocks = File.ReadAllBytes(files.GetFullFileName("file")).Chunk(256).ToArray();
        Assert.Equal(64, blocks.Length);
        Assert.Equal(64, blocks.Select(b => b[0]).Distinct().Count());
        Assert.All(blocks, block => Assert.True(block.All(b => b == block[0])));
    });
}
