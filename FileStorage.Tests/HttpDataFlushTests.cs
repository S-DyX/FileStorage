using FileStorage.Api.Host.Services;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Security.Cryptography;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public async Task FlushLimitReturnsSlotsOnFailureAndCancellation()
    {
        using var sessions = new HttpUploadSessions();
        var slots = (SemaphoreSlim)typeof(HttpUploadSessions)
            .GetField("_flushSlots", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sessions);
        var flush = typeof(HttpUploadSessions)
            .GetMethod("FlushDataAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        int count = slots.CurrentCount;
        try
        {
            using var file = new ControlledFlush(path);
            file.Release.SetResult(true);
            Task Run(CancellationToken token) =>
                ((ValueTask)flush.Invoke(sessions, new object[] { file, token })).AsTask();
            for (int i = 0; i < count; i++) Assert.True(slots.Wait(0));
            using var cancel = new CancellationTokenSource();
            var pending = Run(cancel.Token);
            Assert.False(pending.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(0, file.Calls);
            slots.Release(count);
            await Run(default);
            await Assert.ThrowsAsync<IOException>(() => Run(default));
            Assert.Equal(count, slots.CurrentCount);
            await Run(default);
            Assert.Equal(3, file.Calls);
            Assert.False(file.OnPool);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SaturatedDiskWorkersCancelOnlyBeforeTheBarrierAndDrainOnShutdown()
    {
        const string setting = "FILESTORAGE_HttpUploadFlushParallel";
        var old = Environment.GetEnvironmentVariable(setting);
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        var files = new List<ControlledFlush>();
        var pending = new List<Task>();
        try
        {
            Environment.SetEnvironmentVariable(setting, "8");
            using var sessions = new HttpUploadSessions();
            var flush = typeof(HttpUploadSessions).GetMethod("FlushDataAsync", Private);
            Task Submit(CancellationToken token)
            {
                var file = new ControlledFlush(Path.Combine(root, files.Count.ToString()));
                files.Add(file);
                var task = ((ValueTask)flush.Invoke(sessions, new object[] { file, token })).AsTask();
                pending.Add(task);
                return task;
            }

            using var active = new CancellationTokenSource();
            using var queued = new CancellationTokenSource();
            for (int i = 0; i < 4; i++) _ = Submit(active.Token);
            await Task.WhenAll(files.Select(f => f.Started.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            var canceled = Submit(queued.Token);
            var last = Submit(default);
            queued.Cancel();
            active.Cancel();
            Assert.All(pending, t => Assert.False(t.IsCompleted));
            Assert.Equal(0, files[4].Calls);
            Assert.Equal(0, files[5].Calls);
            sessions.Dispose();
            foreach (var file in files) file.Release.TrySetResult(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            await Task.WhenAll(pending.Take(4).Append(last)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, files[4].Calls);
            Assert.Equal(1, files[5].Calls);
            Assert.All(files, f => Assert.False(f.OnPool));
        }
        finally
        {
            Environment.SetEnvironmentVariable(setting, old);
            foreach (var file in files) file.Release.TrySetResult(true);
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
            foreach (var file in files) file.Dispose();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public Task MergedWritesFlushEachAcceptedBlockOnceAndSkipReplays() => WithGroupedUploads(async root =>
    {
        int writes = 0, flushes = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter.Name == "FileStorage.Http.Upload") self.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            if (instrument.Name == "block_write") Interlocked.Increment(ref writes);
            if (instrument.Name == "block_flush") Interlocked.Increment(ref flushes);
        });
        listener.Start();
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            var prefix = new byte[2 * 1048576 + 17];
            new Random(28).NextBytes(prefix);
            Assert.Equal(200, await Block(http, 'a', prefix));
            Assert.Equal(17, writes);
            Assert.Equal(1, flushes);
            Assert.Equal(200, await Block(http, 'a', prefix));
            Assert.Equal(17, writes);
            Assert.Equal(1, flushes);
            Assert.Equal(200, await Block(http, 'a', new byte[17], true, prefix));
            Assert.Equal(2, flushes);
            Assert.Equal(200, await Block(http, 'b', prefix, true));
            Assert.Equal(3, flushes);
            Assert.Equal(35, writes);
        }, root);
    });

    [Fact]
    public Task SaturatedLargeBufferPoolFallsBackWithoutWaiting() => WithGroupedUploads(async root =>
    {
        var pool = (SemaphoreSlim)typeof(HttpUploadSessions)
            .GetField("LargeBuffers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        int acquired = 0;
        try
        {
            while (pool.Wait(0)) acquired++;
            Assert.Equal(8, acquired);
            await WithHttp(async endpoint =>
            {
                using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
                byte[] prefix = new byte[1048576 + 13];
                new Random(28).NextBytes(prefix);
                Assert.Equal(200, await Block(http, 'a', prefix).WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(prefix.SequenceEqual(File.ReadAllBytes(Assert.Single(Directory.GetFiles(Stage(root), "*.part")))));
                Assert.Equal(0, pool.CurrentCount);
            }, root);
        }
        finally { if (acquired > 0) pool.Release(acquired); }
    });

    private sealed class DelayedOutput : MemoryStream
    {
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Started.TrySetResult(true);
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Write(buffer.Span);
        }
    }

    [Fact]
    public async Task CorruptTailWaitsForOutstandingWriteBeforeRollback()
    {
        using var sessions = new HttpUploadSessions();
        var copy = typeof(HttpUploadSessions).GetMethod("CopyBlock", BindingFlags.Instance | BindingFlags.NonPublic);
        var bytes = new byte[128 * 1024 + 17];
        new Random(28).NextBytes(bytes);
        using var input = new MemoryStream(bytes);
        using var output = new DelayedOutput();
        var pending = (Task<bool>)copy.Invoke(sessions, new object[]
            { input, output, bytes.LongLength, new string('0',64), CancellationToken.None });
        await output.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pending.IsCompleted);
        Assert.Equal(bytes.LongLength, input.Position);
        output.Resume.SetResult(true);
        Assert.False(await pending);
        Assert.True(bytes.AsSpan(0, 128 * 1024).SequenceEqual(output.ToArray()));
    }

    [Fact]
    public Task BadLargeTailLeavesAcknowledgedPrefixUntouched() => WithGroupedUploads(async root =>
    {
        var prefix = new byte[1048576];
        new Random(28).NextBytes(prefix);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', prefix));
            var previous = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(
                Convert.ToHexString(SHA256.HashData(prefix)))));
            using var body = new ByteArrayContent(new byte[1048576 + 17]);
            body.Headers.ContentType = new("application/octet-stream");
            using var response = await http.PostAsync($"api/v1/filestorage/upload-block?id={new string('a', 40)}&session={new string('a', 64)}&offset={prefix.Length}&final=true&sha256={new string('0',64)}&previous={previous}", body);
            Assert.Equal(422, (int)response.StatusCode);
            Assert.True(prefix.SequenceEqual(File.ReadAllBytes(Assert.Single(Directory.GetFiles(Stage(root), "*.part")))));
        }, root);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', new byte[] { 28 }, true, prefix));
        }, root);
    });
}
