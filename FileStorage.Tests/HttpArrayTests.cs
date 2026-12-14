using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using Xunit;

namespace FileStorage.Tests;

public partial class HttpStorageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveArrayUsesOneBinaryPost(bool folder)
    {
        byte[] bytes = { 1, 0, 255 };
        using var handler = new Handler
        {
            Reply = message =>
            {
                Assert.Equal(HttpMethod.Post, message.Method);
                Assert.EndsWith("/save-binary", message.RequestUri.AbsolutePath);
                Assert.Equal("application/octet-stream", message.Content.Headers.ContentType.MediaType);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), message.Headers.GetValues("X-File-SHA256").Single());
                Assert.Equal("сессия+%", Uri.UnescapeDataString(message.Headers.GetValues("X-File-Session").Single()));
                Assert.Contains("name=a%26b", message.RequestUri.Query);
                if (folder)
                {
                    Assert.Contains("folderId=" + "dir".GetSha1Hash(), message.RequestUri.Query);
                    Assert.Contains("id=" + "file".GetSha1Hash(), message.RequestUri.Query);
                }
                else Assert.Contains("id=a%23b", message.RequestUri.Query);
                using var body = message.Content.ReadAsStream();
                using var output = new MemoryStream();
                body.CopyTo(output);
                Assert.Equal(bytes, output.ToArray());
                return new(HttpStatusCode.OK);
            }
        };
        if (folder) new FolderStorageRestService(Settings, handler).Write("dir", "file", "a&b", bytes, "сессия+%");
        else new FileStorageRestService(Settings, handler).SaveBytes("a#b", bytes, "a&b", "сессия+%");
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public void ArrayLegacyFallbackPreservesSessionAndPayload(HttpStatusCode status)
    {
        byte[] bytes = { 0, 255 };
        using var handler = new Handler
        {
            Reply = message =>
            {
                if (message.RequestUri.AbsolutePath.EndsWith("/save-binary")) return new(status);
                Assert.EndsWith("/savebytes", message.RequestUri.AbsolutePath);
                using var json = JsonDocument.Parse(message.Content.ReadAsStream());
                Assert.Equal("s", json.RootElement.GetProperty("SessionId").GetString());
                Assert.True(json.RootElement.GetProperty("Close").GetBoolean());
                Assert.Equal(bytes, json.RootElement.GetProperty("Bytes").GetBytesFromBase64());
                return new(HttpStatusCode.OK);
            }
        };
        new FileStorageRestService(Settings, handler).SaveBytes("id", bytes, null, "s");
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public void EmptyArrayStillClosesLegacySession()
    {
        using var handler = new Handler
        {
            Reply = message =>
            {
                Assert.EndsWith("/savebytes", message.RequestUri.AbsolutePath);
                using var json = JsonDocument.Parse(message.Content.ReadAsStream());
                Assert.Empty(json.RootElement.GetProperty("Bytes").GetBytesFromBase64());
                Assert.True(json.RootElement.GetProperty("Close").GetBoolean());
                return new(HttpStatusCode.OK);
            }
        };
        new FileStorageRestService(Settings, handler).SaveBytes("id", Array.Empty<byte>(), null, "s");
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void ArrayNeverRetriesAmbiguousFailure(HttpStatusCode status)
    {
        using var handler = new Handler { Reply = _ => new(status) };
        var client = new FileStorageRestService(Settings, handler);
        Assert.Throws<HttpRequestException>(() => client.SaveBytes("id", new byte[] { 1 }, null, null));
        Assert.Equal(1, handler.Count);
    }
}

public partial class ResourceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SmallBufferedUploadComparesTheEntireFile(bool folder) => WithHttp(async endpoint =>
    {
        var files = new FileStorageRestService(endpoint);
        var folders = new FolderStorageRestService(endpoint);
        var id = new string('b', 40);
        var data = new byte[65536];
        new Random(18).NextBytes(data);
        async Task SaveAndVerify()
        {
            using var input = new MemoryStream(data);
            if (folder) await folders.WriteAsync("dir", id, "dirs", input);
            else await files.SaveBytesAsync(id, "docs", input);
            var result = folder ? folders.Read("dir", id, 0, data.Length, "dirs") : files.GetBytes(id, 0, data.Length, "docs");
            Assert.Equal(data, result);
        }

        await SaveAndVerify();
        await SaveAndVerify();
        data[^1] ^= 1;
        await SaveAndVerify();
        Array.Fill(data, (byte)'x');
        await SaveAndVerify();
    });

    [Theory]
    [InlineData(false, 65537)]
    [InlineData(true, 1048575)]
    public Task BinaryArrayUsesOnlyVerifiedBytes(bool folder, int size) => WithHttp(endpoint =>
    {
        var files = new FileStorageRestService(endpoint);
        var folders = new FolderStorageRestService(endpoint);
        var id = new string('b', 40);
        var data = new byte[size];
        new Random(21).NextBytes(data);
        for (int i = 0; i < 3; i++)
        {
            if (i == 2) data[^1] ^= 1;
            if (folder) folders.Write("dir", id, "dirs", data, null);
            else files.SaveBytes(id, data, "docs", null);
            var result = folder ? folders.Read("dir", id, 0, size + 1, "dirs") :
                files.GetBytes(id, 0, size + 1, "docs");
            Assert.True(data.AsSpan().SequenceEqual(result));
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task BinaryArrayCanFinishOldSessionAndReplaceSameId() => WithHttp(async endpoint =>
    {
        string id = new string('b', 40);
        using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host + "/api/v1/filestorage/") };
        using var start = await http.PostAsJsonAsync("savebytes", new
        {
            Id = id, Bytes = new byte[] { 1, 2 }, SessionId = "сессия+%", Close = false
        });
        start.EnsureSuccessStatusCode();
        var client = new FileStorageRestService(endpoint);
        client.SaveBytes(id, new byte[] { 3, 4 }, null, "сессия+%");
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, client.GetBytes(id, 0, 10, null));
        client.SaveBytes(id, new byte[] { 5 }, null, "сессия+%");
        Assert.Equal(new byte[] { 5 }, client.GetBytes(id, 0, 10, null));
        using var invalid = new ByteArrayContent(new byte[] { 8 });
        invalid.Headers.ContentType = new("application/octet-stream");
        invalid.Headers.Add("X-File-SHA256", new string('0', 64));
        using var response = await http.PostAsync("save-binary?id=" + id, invalid);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(new byte[] { 5 }, client.GetBytes(id, 0, 10, null));
    });
}
