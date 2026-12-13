using FileStorage.Contracts.Rest.Impl.FileStorage;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public Task HttpSmallReceiptsSurviveRestartAndDoNotRepublish() => WithUploadRoot(async root =>
    {
        byte[] original = { 1, 2, 3 };
        var id = new string('a', 40);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', original, true));
            new FileStorageRestService(endpoint).SaveBytes(id, new byte[] { 9 }, null, "new");
        }, root);
        Assert.Empty(Directory.GetFiles(Stage(root), "*.done"));
        Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', original, true));
            Assert.Equal(409, await Block(http, 'a', new byte[] { 7 }, true));
            Assert.Equal(new byte[] { 9 }, new FileStorageRestService(endpoint).GetBytes(id, 0, 1, null));
        }, root);
    });

    [Fact]
    public Task HttpPendingIntentIsDiscardedBeforePartRemoval() => WithUploadRoot(async root =>
    {
        byte[] data = { 4, 5 };
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'b', data, true));
        }, root);
        // Model the state after the intent was persisted but before the file was moved.
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { "Default", null, new string('b', 40), new string('b', 64) })));
        var part = Path.Combine(Stage(root), key + ".part");
        await File.WriteAllBytesAsync(part, data);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'c', data, true));
            Assert.False(File.Exists(part));
        }, root);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'b', new byte[] { 8 }, true));
            Assert.Equal(new byte[] { 8 }, new FileStorageRestService(endpoint).GetBytes(new string('b', 40), 0, 1, null));
        }, root);
    });

    [Fact]
    public Task HttpLockedPartKeepsItsConfirmedPrefix() => WithUploadRoot(async root =>
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            byte[] prefix = { 1, 2, 3 };
            byte[] suffix = { 4, 5 };
            Assert.Equal(200, await Block(http, 'a', prefix));
            var part = Assert.Single(Directory.GetFiles(Stage(root), "*.part"));
            async Task<FileStream> LockPart()
            {
                for (int attempt = 0; ; attempt++)
                {
                    try { return File.Open(part, FileMode.Open, FileAccess.Read, FileShare.None); }
                    catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) && attempt < 20)
                    {
                        await Task.Delay(20, limit.Token);
                    }
                }
            }
            using (await LockPart())
                Assert.Equal(503, await Block(http, 'a', suffix, true, prefix).WaitAsync(limit.Token));
            Assert.Equal(prefix, File.ReadAllBytes(part));
            Assert.Single(Directory.GetFiles(Stage(root), "*.json"));
            Task<int> pending;
            using (await LockPart())
            {
                pending = Block(http, 'a', suffix, true, prefix);
                await Task.Delay(60, limit.Token);
            }
            Assert.Equal(200, await pending.WaitAsync(limit.Token));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 },
                new FileStorageRestService(endpoint).GetBytes(new string('a', 40), 0, 5, null));
        }, root);
    });

    [Fact]
    public Task HttpLegacyDoneReceiptStillPreventsReplay() => WithUploadRoot(async root =>
    {
        Directory.CreateDirectory(Stage(root));
        byte[] data = { 12, 34 };
        string id = new string('a', 40);
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { "Default", null, id, new string('a', 64) })));
        var hash = Convert.ToHexString(SHA256.HashData(data));
        var entry = new
        {
            Offset = data.Length, LastStart = 0, FirstLength = data.Length, LastHash = hash, FirstHash = hash,
            Chain = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(hash))),
            FirstFinal = true, Complete = true, Expires = DateTime.UtcNow.AddMinutes(10)
        };
        await File.WriteAllBytesAsync(Path.Combine(Stage(root), key + ".done"), JsonSerializer.SerializeToUtf8Bytes(entry));
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', data, true));
            Assert.False(new FileStorageRestService(endpoint).Exists(id, null));
        }, root);
    });

    [Fact]
    public Task HttpDamagedSlotDoesNotAffectOtherReceipts() => WithUploadRoot(async root =>
    {
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', new byte[] { 1 }, true));
            Assert.Equal(200, await Block(http, 'b', new byte[] { 2 }, true));
        }, root);
        string index = Path.Combine(Stage(root), "receipts.v1");
        var records = await File.ReadAllBytesAsync(index);
        records[32] ^= 0xff;
        await File.WriteAllBytesAsync(index, records);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', new byte[] { 3 }, true));
            Assert.Equal(409, await Block(http, 'b', new byte[] { 3 }, true));
        }, root);
        Assert.Equal(records.LongLength, new FileInfo(index).Length);
    });

    [Fact]
    public Task HttpSmallConcurrentReceiptsRecoverIndependently() => WithUploadRoot(async root =>
    {
        const int count = 128;
        var data = new byte[65536];
        new Random(16).NextBytes(data);
        await WithHttp(async endpoint =>
        {
            var files = new FileStorageRestService(endpoint);
            await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
            {
                using var input = new MemoryStream(data);
                await files.SaveBytesAsync(i.ToString("X40"), "files", input, $"session-{i}");
            }));
        }, root);
        Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
        await WithHttp(async endpoint =>
        {
            var files = new FileStorageRestService(endpoint);
            await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
            {
                using var input = new MemoryStream(new byte[] { 0 });
                var conflict = await Assert.ThrowsAsync<HttpRequestException>(() =>
                    files.SaveBytesAsync(i.ToString("X40"), "files", input, $"session-{i}"));
                Assert.Equal(System.Net.HttpStatusCode.Conflict, conflict.StatusCode);
            }));
        }, root);
    });
}

