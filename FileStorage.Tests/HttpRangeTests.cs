using System.Net;
using System.Net.Http.Headers;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public Task HttpRangesReadStoredBytesAndDistinguishMissingFromEof() => WithHttp(async endpoint =>
    {
        var files = new FileStorageRestService(endpoint);
        var folders = new FolderStorageRestService(endpoint);
        var data = Enumerable.Repeat((byte)'a', 8192).ToArray();
        data[^2] = 123;
        string id = new string('b', 40);
        await files.SaveBytesAsync(id, "docs", new MemoryStream(data));
        await folders.WriteAsync("папка", "a+b", "dirs", new MemoryStream(data));
        Assert.Equal(data[^3..], files.GetBytes(id, data.Length - 3, 500, "docs"));
        Assert.Equal(data[^3..], folders.Read("папка", "a+b", data.Length - 3, 500, "dirs"));
        Assert.Empty(files.GetBytes(id, data.Length, 5, "docs"));
        Assert.Empty(folders.Read("папка", "a+b", data.Length + 5, 5, "dirs"));
        Assert.Null(files.GetBytes(new string('f', 40), 0, 3, "docs"));
        Assert.Null(folders.Read("папка", "missing", 0, 3, "dirs"));
    });
}

public partial class HttpStorageTests
{
    private static HttpResponseMessage Partial(byte[] data, long from, long to, long length)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, length);
        return new(HttpStatusCode.PartialContent) { Content = content };
    }

    [Fact]
    public void ReadsUseInclusiveRangesAndEncodedNames()
    {
        using var handler = new Handler
        {
            Reply = request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("bytes=7-9", request.Headers.Range.ToString());
                Assert.Equal("identity", request.Headers.AcceptEncoding.ToString());
                var uri = request.RequestUri;
                if (uri.AbsolutePath == "/api/v1/filestorage/stream")
                    Assert.Equal("?id=a%23b&name=x%26y", uri.Query);
                else
                {
                    Assert.Equal("/api/v1/folderstorage/stream", uri.AbsolutePath.ToLowerInvariant());
                    Assert.Equal($"?folderId={"dir".GetSha1Hash()}&fileId={"file".GetSha1Hash()}&name=x%26y", uri.Query);
                }
                return Partial(new byte[] { 4, 5, 6 }, 7, 9, 100);
            }
        };
        var files = new FileStorageRestService(Settings, handler);
        var dirs = new FolderStorageRestService(Settings, handler);
        Assert.Null(files.GetBytes("a#b", 7, 0, null));
        Assert.Null(dirs.Read("dir", "file", 7, -1, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => files.GetBytes("id", -1, 3, null));
        Assert.Equal(new byte[] { 4, 5, 6 }, files.GetBytes("a#b", 7, 3, "x&y"));
        Assert.Equal(new byte[] { 4, 5, 6 }, dirs.Read("dir", "file", 7, 3, "x&y"));
        Assert.Equal(2, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public void LegacyRangeRetriesOnceWithoutRange(HttpStatusCode status)
    {
        using var handler = new Handler
        {
            Reply = request =>
            {
                if (request.RequestUri.AbsolutePath.EndsWith("/stream"))
                    return new(status) { Content = new ByteArrayContent(new byte[8]) };
                Assert.Null(request.Headers.Range);
                Assert.Equal("/api/v1/filestorage/getbytes?id=f&offset=2&count=3&name=x%26y", request.RequestUri.PathAndQuery);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"Bytes\":\"AQID\"}") };
            }
        };
        Assert.Equal(new byte[] { 1, 2, 3 }, new FileStorageRestService(Settings, handler).GetBytes("f", 2, 3, "x&y"));
        Assert.Equal(2, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable)]
    public void RangeErrorsAreNotRetried(HttpStatusCode status)
    {
        using var handler = new Handler { Reply = _ => new(status) };
        var client = new FileStorageRestService(Settings, handler);
        Assert.Equal(status, Assert.Throws<HttpRequestException>(() => client.GetBytes("id", 1, 1, null)).StatusCode);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public void RangeRejectsWrongOffsetShortRangeAndWrongBodyLength()
    {
        using var handler = new Handler();
        var client = new FileStorageRestService(Settings, handler);
        handler.Reply = _ => Partial(new byte[3], 0, 2, 20);
        Assert.Throws<InvalidDataException>(() => client.GetBytes("id", 1, 3, null));
        handler.Reply = _ => Partial(new byte[2], 1, 2, 20);
        Assert.Throws<InvalidDataException>(() => client.GetBytes("id", 1, 3, null));
        handler.Reply = _ => Partial(new byte[2], 1, 3, 20);
        Assert.Throws<InvalidDataException>(() => client.GetBytes("id", 1, 3, null));
        handler.Reply = _ =>
        {
            var response = Partial(new byte[1], 1, 3, 20);
            response.Content.Headers.ContentLength = 3;
            return response;
        };
        Assert.Throws<EndOfStreamException>(() => client.GetBytes("id", 1, 3, null));
        Assert.Equal(4, handler.Count);
    }

    [Fact]
    public void RangeEndDoesNotWrapAndEmptyFileIsEof()
    {
        using var handler = new Handler
        {
            Reply = request =>
            {
                Assert.Equal($"bytes={long.MaxValue - 1}-{long.MaxValue}", request.Headers.Range.ToString());
                var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0);
                return response;
            }
        };
        Assert.Empty(new FileStorageRestService(Settings, handler).GetBytes("id", long.MaxValue - 1, 3, null));
    }

    [Theory]
    [InlineData("{\"offset\":9,\"bytes\":\"AQI=\"}")]
    [InlineData("{\"offset\":1,\"bytes\":\"AQID\"}")]
    public void LegacyRangeChecksOffsetAndSize(string json)
    {
        using var handler = new Handler
        {
            Reply = request => request.Headers.Range != null ? new(HttpStatusCode.MethodNotAllowed)
                : new(HttpStatusCode.OK) { Content = new StringContent(json) }
        };
        var client = new FileStorageRestService(Settings, handler);
        Assert.Throws<InvalidDataException>(() => client.GetBytes("id", 1, 2, null));
        Assert.Equal(2, handler.Count);
    }

    private sealed class FragmentedBody : MemoryStream
    {
        public FragmentedBody(byte[] data) : base(data) { }
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            => base.ReadAsync(buffer[..1], token);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void RangeWithoutContentLengthChecksActualBytes(int length)
    {
        using var stream = new FragmentedBody(new byte[length]);
        using var handler = new Handler
        {
            Reply = _ =>
            {
                var content = new StreamContent(stream);
                content.Headers.ContentRange = new ContentRangeHeaderValue(1, 3, 10);
                return new(HttpStatusCode.PartialContent) { Content = content };
            }
        };
        var client = new FileStorageRestService(Settings, handler);
        if (length == 3) Assert.Equal(new byte[3], client.GetBytes("id", 1, 3, null));
        else Assert.Throws<InvalidDataException>(() => client.GetBytes("id", 1, 3, null));
        Assert.False(stream.CanRead);
    }

    private sealed class SlowBody : MemoryStream
    {
        public SlowBody() : base(new byte[1]) { }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            return 0;
        }
    }

    [Fact]
    public void TimeoutIncludesReadingBodyAfterHeaders()
    {
        using var stream = new SlowBody();
        using var handler = new Handler
        {
            Timeout = TimeSpan.FromMilliseconds(500),
            Reply = _ =>
            {
                var content = new StreamContent(stream);
                content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 1);
                return new(HttpStatusCode.PartialContent) { Content = content };
            }
        };
        var client = new FileStorageRestService(Settings, handler);
        Assert.ThrowsAny<OperationCanceledException>(() => client.GetBytes("id", 0, 1, null));
        Assert.False(stream.CanRead);
        Assert.Equal(1, handler.Count);
    }
}
