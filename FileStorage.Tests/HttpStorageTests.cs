using System.Net;
using System.Text.Json;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using Service.Registry.Common.Entities;
using Xunit;

namespace FileStorage.Tests;

public partial class HttpStorageTests
{
    private static readonly RestClientResponseSettings Settings = new() { Host = "http://localhost:11580/" };

    private sealed class Handler : HttpMessageHandler, IHttpClientFactory
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Reply;
        public int Count;
        public TimeSpan Timeout = TimeSpan.FromSeconds(100);
        public HttpClient CreateClient(string name) => new(this, false) { Timeout = Timeout };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            await Task.Yield();
            return Reply(request);
        }
    }

    [Fact]
    public async Task ParallelDownloadsUseOneRequestEachAndKeepDestinationsOpen()
    {
        using var handler = new Handler
        {
            Reply = request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/api/v1/filestorage/stream", request.RequestUri.AbsolutePath);
                Assert.Contains("&name=a%26b%20%2B", request.RequestUri.Query);
                return new(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri.Query) };
            }
        };
        var client = new FileStorageRestService(Settings, handler);
        await Task.WhenAll(Enumerable.Range(0, 64).Select(async i =>
        {
            using var output = new MemoryStream();
            await client.WriteToStreamAsync("f#" + i, "a&b +", output);
            Assert.True(output.CanWrite);
            Assert.Equal($"?id=f%23{i}&name=a%26b%20%2B", System.Text.Encoding.UTF8.GetString(output.ToArray()));
        }));
        Assert.Equal(64, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task LegacyFolderUsesSameHashedIdsForAllRequests(HttpStatusCode status)
    {
        using var handler = new Handler
        {
            Reply = request =>
            {
                var uri = request.RequestUri;
                Assert.StartsWith($"?folderId={"dir".GetSha1Hash()}&fileId={"file".GetSha1Hash()}&name=docs", uri.Query);
                if (uri.AbsolutePath.EndsWith("/stream")) return new(status);
                var body = uri.AbsolutePath.EndsWith("/size") ? "{\"size\":3}" :
                    uri.Query.Contains("offset=0&count=3") ? "{\"bytes\":\"AQI=\"}" :
                    uri.Query.Contains("offset=2&count=1") ? "{\"bytes\":\"Aw==\"}" : throw new InvalidDataException();
                return new(HttpStatusCode.OK) { Content = new StringContent(body) };
            }
        };
        using var sink = new MemoryStream();
        await new FolderStorageRestService(Settings, handler).ReadAsync("dir", "file", "docs", sink);
        Assert.Equal(new byte[] { 1, 2, 3 }, sink.ToArray());
        Assert.Equal(4, handler.Count);
    }

    [Fact]
    public async Task ServerErrorDoesNotTriggerFallbackOrWriteErrorBody()
    {
        using var handler = new Handler { Reply = _ => new(HttpStatusCode.Forbidden) { Content = new StringContent("error") } };
        using var sink = new MemoryStream();
        var client = new FileStorageRestService(Settings, handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.WriteToStreamAsync("id", null, sink));
        Assert.Equal(1, handler.Count);
        Assert.Equal(0, sink.Length);
        handler.Reply = _ => new(HttpStatusCode.NoContent);
        await client.WriteToStreamAsync("id", null, sink);
        Assert.Null(await client.OpenReadAsync("id", null));
        Assert.Equal(3, handler.Count);
    }

    private sealed class Pending : MemoryStream
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken token)
        {
            Started.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        }
    }

    [Fact]
    public async Task CancellationAfterHeadersReleasesResponse()
    {
        using var body = new Pending();
        using var handler = new Handler { Reply = _ => new(HttpStatusCode.OK) { Content = new StreamContent(body) } };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var op = new FileStorageRestService(Settings, handler).WriteToStreamAsync("id", null, Stream.Null, cts.Token);
        await body.Started.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => op);
        Assert.False(body.CanRead);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public void UploadPreservesJsonAndFinalBlock()
    {
        var bytes = new byte[3 * 65536 + 1];
        new Random(17).NextBytes(bytes);
        using var input = new MemoryStream(bytes);
        using var output = new MemoryStream();
        using var handler = new Handler
        {
            Reply = request =>
            {
                if (request.RequestUri.AbsolutePath.EndsWith("/upload-block")) return new(HttpStatusCode.NotFound);
                Assert.Equal("application/json", request.Content.Headers.ContentType.MediaType);
                using var json = JsonDocument.Parse(request.Content.ReadAsStream());
                var root = json.RootElement;
                Assert.Equal("сессия+", root.GetProperty("SessionId").GetString());
                Assert.Equal("id", root.GetProperty("Id").GetString());
                output.Write(root.GetProperty("Bytes").GetBytesFromBase64());
                Assert.Equal(output.Length == bytes.Length, root.GetProperty("Close").GetBoolean());
                return new(HttpStatusCode.OK);
            }
        };
        new FileStorageRestService(Settings, handler).SaveBytes("id", null, input, "сессия+");
        Assert.Equal(5, handler.Count);
        Assert.True(input.CanRead);
        Assert.Equal(bytes, output.ToArray());
    }
}
