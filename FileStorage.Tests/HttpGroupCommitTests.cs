using FileStorage.Api.Host.Services;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using System.Reflection;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private sealed class ControlledFlush : FileStream
    {
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        internal bool OnPool;
        internal ControlledFlush(string path) : base(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1) { }

        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                OnPool |= Thread.CurrentThread.IsThreadPoolThread;
                if (++Calls == 1)
                {
                    Started.SetResult(true);
                    if (!Release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                }
                else if (Calls == 2) throw new IOException("Injected group failure");
            }
            base.Flush(flushToDisk);
        }
    }

    [Fact]
    public async Task RejectedDrainFaultsBatchAndAllowsAnotherAttempt()
    {
        using var sessions = new HttpUploadSessions();
        var workers = (IDisposable)typeof(HttpUploadSessions).GetField("_disk", Private).GetValue(sessions);
        workers.Dispose();
        var type = typeof(HttpUploadSessions).GetNestedType("CommitQueue", BindingFlags.NonPublic);
        var queue = Activator.CreateInstance(type, Private, null, new object[] { null, workers }, null);
        var commit = type.GetMethod("Commit", Private);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var task = (Task)commit.Invoke(queue, new object[] { 0L, new byte[4096] });
            await Assert.ThrowsAsync<ObjectDisposedException>(() => task.WaitAsync(TimeSpan.FromSeconds(2)));
        }
    }

    [Fact]
    public async Task FailedGroupDoesNotAcknowledgeAnyWaiterAndNextGroupCanCommit()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var file = new ControlledFlush(path);
            using var sessions = new HttpUploadSessions();
            var workers = typeof(HttpUploadSessions).GetField("_disk", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sessions);
            var type = typeof(HttpUploadSessions).GetNestedType("CommitQueue", BindingFlags.NonPublic);
            var queue = Activator.CreateInstance(type, BindingFlags.NonPublic | BindingFlags.Instance,
                null, new object[] { file, workers }, null);
            var method = type.GetMethod("Commit", BindingFlags.Instance | BindingFlags.NonPublic);
            Task Commit(int index) => (Task)method.Invoke(queue, new object[] { index * 4096L, new byte[4096] });
            var first = Commit(0);
            await file.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var batch = Enumerable.Range(1, 8).Select(Commit).ToArray();
            Assert.False(first.IsCompleted);
            Assert.All(batch, item => Assert.False(item.IsCompleted));
            file.Release.SetResult(true);
            await first;
            foreach (var item in batch) await Assert.ThrowsAsync<IOException>(() => item);
            await Commit(9);
            Assert.Equal(3, file.Calls);
            Assert.False(file.OnPool);
        }
        finally { File.Delete(path); }
    }

    private static async Task WithGroupedUploads(Func<string, Task> test)
    {
        const string variable = "FILESTORAGE_HttpUploadGroupCommit";
        var old = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "true");
            await WithUploadRoot(test);
        }
        finally { Environment.SetEnvironmentVariable(variable, old); }
    }

    [Fact]
    public Task DamagedPageFallsBackToPreviousPrefixWithoutAffectingOtherSessions() => WithGroupedUploads(async root =>
    {
        var first = new byte[131072];
        new Random(27).NextBytes(first);
        var second = new byte[first.Length];
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', first));
            Assert.Equal(200, await Block(http, 'a', second, false, first));
            Assert.Equal(200, await Block(http, 'b', first, true));
        }, root);
        string pages = Path.Combine(Stage(root), "checkpoints.v1");
        using (var file = File.OpenWrite(pages))
        {
            file.Position = 4096 + 80;
            file.WriteByte(0xff);
        }
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(409, await Block(http, 'b', second, true));
            var part = Assert.Single(Directory.GetFiles(Stage(root), "*.part"));
            Assert.True(first.SequenceEqual(File.ReadAllBytes(part)));
            Assert.Equal(200, await Block(http, 'a', second, true, first));
            using var output = new MemoryStream();
            await new FileStorageRestService(endpoint).WriteToStreamAsync(new string('a', 40), null, output);
            Assert.True(first.Concat(second).SequenceEqual(output.ToArray()));
        }, root);
    });

    [Fact]
    public Task ExistingSessionsKeepTheirFormatAcrossModeChanges() => WithUploadRoot(async root =>
    {
        const string variable = "FILESTORAGE_HttpUploadGroupCommit";
        var old = Environment.GetEnvironmentVariable(variable);
        byte[] prefix = { 1, 2, 3 };
        byte[] tail = { 4 };
        async Task Request(string mode, char key, bool final)
        {
            Environment.SetEnvironmentVariable(variable, mode);
            await WithHttp(async endpoint =>
            {
                using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
                Assert.Equal(200, await Block(http, key, final ? tail : prefix, final, final ? prefix : null));
            }, root);
        }
        try
        {
            await Request("false", 'a', false);
            await Request("true", 'b', false);
            Assert.Single(Directory.GetFiles(Stage(root), "*.json"));
            await Request("true", 'a', true);
            await Request("false", 'b', true);
            Assert.Single(Directory.GetFiles(Stage(root), "*.done"));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            await Request("false", 'b', true);
        }
        finally { Environment.SetEnvironmentVariable(variable, old); }
    });

    [Fact]
    public Task FailedGroupedPublishCanResumeAfterRestart() => WithGroupedUploads(async root =>
    {
        var storage = DispatchProxy.Create<Core.IFileStorageVirtual, ObservedStorage>();
        ((ObservedStorage)storage).FailMove = true;
        var prefix = new byte[1048576];
        byte[] tail = { 7, 8 };
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', prefix));
            Assert.Equal(500, await Block(http, 'a', tail, true, prefix));
            Assert.True(prefix.SequenceEqual(File.ReadAllBytes(Assert.Single(Directory.GetFiles(Stage(root), "*.part")))));
        }, root, storage);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', tail, true, prefix));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
        }, root);
    });
}
