using FileStorage.Api.Host.Services;
using Microsoft.AspNetCore.Http;
using System.Reflection;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using System.Security.Cryptography;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public Task StartupRejectsSecondWriterAndCanRetry() => WithUploadRoot(root =>
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        var initialize = typeof(HttpUploadSessions).GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic);
        using var sessions = new HttpUploadSessions();
        using (var owner = new HttpUploadSessions())
        {
            initialize.Invoke(owner, new object[] { root });
            var failure = Assert.Throws<TargetInvocationException>(() => initialize.Invoke(sessions, new object[] { root }));
            Assert.Equal(unchecked((int)0x80070020), Assert.IsType<IOException>(failure.InnerException).HResult);
        }
        initialize.Invoke(sessions, new object[] { root });
        return Task.CompletedTask;
    });

    [Fact]
    public Task CanceledWaiterDoesNotCancelSharedRecovery() => WithUploadRoot(async root =>
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Stage(root));
        using var sessions = new HttpUploadSessions();
        var ensure = typeof(HttpUploadSessions).GetMethod("EnsureInitialized", BindingFlags.Instance | BindingFlags.NonPublic);
        Task<bool> Open(CancellationToken token) => ((ValueTask<bool>)ensure.Invoke(sessions,
            new object[] { new DefaultHttpContext { RequestAborted = token }.Request, root })).AsTask();
        Task<bool> second;
        using (File.Create(Path.Combine(Stage(root), "writer.lock")))
        {
            using var cancel = new CancellationTokenSource();
            var first = Open(cancel.Token);
            second = Open(CancellationToken.None);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        Assert.True(await second);
    });

    [Theory]
    [InlineData("writer.lock")]
    [InlineData("receipts.v1")]
    [InlineData("checkpoints.v1")]
    public Task BusyRecoveryPreservesCompletedReceipt(string file) => WithUploadRoot(async root =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var id = new string('a', 40);
        byte[] original = { 1, 2, 3 };
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', original, true));
            new FileStorageRestService(endpoint).SaveBytes(id, new byte[] { 9 }, null, "new");
        }, root);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            using (File.Open(Path.Combine(Stage(root), file), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(503, await Block(http, 'a', original, true));
                Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            }
            Assert.Equal(200, await Block(http, 'a', original, true));
            Assert.Equal(409, await Block(http, 'a', new byte[] { 7 }, true));
            Assert.Equal(new byte[] { 9 }, new FileStorageRestService(endpoint).GetBytes(id, 0, 1, null));
        }, root);
    });

    [Fact]
    public Task ConcurrentFirstUploadsRecoverAfterBriefLock() => WithUploadRoot(async root =>
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Stage(root));
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Task<int[]> uploads;
            using (File.Create(Path.Combine(Stage(root), "receipts.v1")))
            {
                uploads = Task.WhenAll("abcd".Select(key => Block(http, key, new byte[] { 1 }, true)));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!File.Exists(Path.Combine(Stage(root), "writer.lock")))
                    await Task.Delay(5, timeout.Token);
                await Task.Delay(30);
            }
            Assert.All(await uploads, code => Assert.Equal(200, code));
        }, root);
    });

    [Fact]
    public Task LargeArraySignalsRetryWhileDirectoryIsBusy() => WithUploadRoot(async root =>
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Stage(root));
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            byte[] data = new byte[1024 * 1024];
            http.DefaultRequestHeaders.Add("X-File-SHA256", Convert.ToHexString(SHA256.HashData(data)));
            using var content = new ByteArrayContent(data);
            content.Headers.ContentType = new("application/octet-stream");
            string url = "api/v1/filestorage/save-binary?id=" + new string('a', 40);
            using (File.Create(Path.Combine(Stage(root), "writer.lock")))
            {
                using var response = await http.PostAsync(url, content);
                Assert.Equal(503, (int)response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
                Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            }
            using var retry = await http.PostAsync(url, content);
            retry.EnsureSuccessStatusCode();
        }, root);
    });
}
