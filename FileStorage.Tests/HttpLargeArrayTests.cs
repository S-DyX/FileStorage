using System.Net;
using System.Net.Http.Json;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Theory]
    [InlineData(false, 1048576)]
    [InlineData(true, 1048581)]
    [InlineData(false, 16777217)]
    [InlineData(true, 16777217)]
    public Task LargeArraysRoundTripAndCleanStaging(bool folder, int size) => WithUploadRoot(async root =>
    {
        await WithHttp(endpoint =>
        {
            var bytes = new byte[size];
            new Random(19).NextBytes(bytes);
            var files = new FileStorageRestService(endpoint);
            var dirs = new FolderStorageRestService(endpoint);
            string id = new string('a', 40);
            for (int i = 0; i < 2; i++)
            {
                bytes[^1] ^= 1;
                if (folder) dirs.Write("group", "test", "dirs", bytes, null);
                else files.SaveBytes(id, bytes, "docs", null);
                var actual = folder ? dirs.Read("group", "test", 0, size, "dirs") : files.GetBytes(id, 0, size, "docs");
                Assert.True(bytes.AsSpan().SequenceEqual(actual));
            }
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.tmp"));
            return Task.CompletedTask;
        }, root);
    });

    [Fact]
    public Task FailedDigestPreservesTargetAndLegacyPrefix() => WithUploadRoot(async root =>
    {
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host + "/api/v1/filestorage/") };
            string id = new string('b', 40);
            var client = new FileStorageRestService(endpoint);
            client.SaveBytes(id, new byte[] { 9 }, null, null);
            using var start = await http.PostAsJsonAsync("savebytes", new
            {
                Id = id, Bytes = new byte[] { 1, 2 }, SessionId = "сессия+", Close = false
            });
            start.EnsureSuccessStatusCode();
            var data = new byte[1048579];
            Array.Fill(data, (byte)'x');
            using var invalid = new ByteArrayContent(data);
            invalid.Headers.ContentType = new("application/octet-stream");
            invalid.Headers.Add("X-File-SHA256", new string('0', 64));
            invalid.Headers.Add("X-File-Session", Uri.EscapeDataString("сессия+"));
            using var response = await http.PostAsync("save-binary?id=" + id, invalid);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            Assert.Equal(new byte[] { 9 }, client.GetBytes(id, 0, 10, null));
            client.SaveBytes(id, data, null, "сессия+");
            var result = client.GetBytes(id, 0, data.Length + 2, null);
            Assert.Equal(new byte[] { 1, 2 }, result[..2]);
            Assert.True(result.AsSpan(2).SequenceEqual(data));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.tmp"));
        }, root);
    });

    [Fact]
    public Task LargeArrayQuotaFailureLeavesNoPart() => WithUploadRoot(async root =>
    {
        await WithHttp(endpoint =>
        {
            var client = new FileStorageRestService(endpoint);
            var id = new string('a', 40);
            var error = Assert.Throws<HttpRequestException>(() =>
                client.SaveBytes(id, new byte[1048577], "docs", null));
            Assert.Equal(HttpStatusCode.InsufficientStorage, error.StatusCode);
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            var data = new byte[1048576];
            new Random(19).NextBytes(data);
            client.SaveBytes(id, data, "docs", null);
            Assert.True(data.AsSpan().SequenceEqual(client.GetBytes(id, 0, data.Length, "docs")));
            return Task.CompletedTask;
        }, root);
    }, 1048576);
}

public partial class HttpStorageTests
{
    [Fact]
    public void LargeArrayUsesExpectContinueAndFallsBackOnlyOnMissingRoute()
    {
        using var handler = new Handler
        {
            Reply = message =>
            {
                if (message.RequestUri.AbsolutePath.EndsWith("/save-binary-large"))
                {
                    Assert.True(message.Headers.ExpectContinue);
                    Assert.Equal(16777217L, message.Content.Headers.ContentLength);
                    return new(HttpStatusCode.NotFound);
                }
                Assert.EndsWith("/savebytes", message.RequestUri.AbsolutePath);
                Assert.Equal("application/json", message.Content.Headers.ContentType.MediaType);
                return new(HttpStatusCode.OK);
            }
        };
        new FileStorageRestService(Settings, handler).SaveBytes("id", new byte[16777217], null, "session");
        Assert.Equal(2, handler.Count);
    }
}
