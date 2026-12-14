using FileStorage.Core;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    public class ObservedStorage : System.Reflection.DispatchProxy
    {
        private readonly FileStorageVirtual _storage = new();
        public readonly List<string> Sources = new();
        public volatile bool FailMove;

        protected override object Invoke(System.Reflection.MethodInfo method, object[] args)
        {
            if (method.Name == nameof(IFileStorageVirtual.Move))
            {
                Sources.Add((string)args[0]);
                if (FailMove) throw new IOException("Simulated publication failure");
            }
            return method.Invoke(_storage, args);
        }
    }

    [Fact]
    public Task BinaryArrayRestoresPrefixOnPublicationFailure()
    {
        var storage = System.Reflection.DispatchProxy.Create<IFileStorageVirtual, ObservedStorage>();
        var observer = (ObservedStorage)storage;
        return WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host + "/api/v1/filestorage/") };
            var id = new string('b', 40);
            using var start = await http.PostAsJsonAsync("savebytes", new
            {
                Id = id, Bytes = new byte[] { 1, 2 }, SessionId = "retry", Close = false
            });
            start.EnsureSuccessStatusCode();
            var client = new FileStorageRestService(endpoint);
            void Finish() => client.SaveBytes(id, new byte[] { 3, 4 }, null, "retry");
            observer.FailMove = true;
            Assert.Throws<HttpRequestException>(Finish);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Assert.Single(observer.Sources)));
            observer.FailMove = false;
            Finish();
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, client.GetBytes(id, 0, 10, null));
        }, storage: storage);
    }

    [Fact]
    public Task HttpPublishesOriginalPartAndCleansCompressionWorkspace() => WithUploadRoot(async root =>
    {
        var storage = System.Reflection.DispatchProxy.Create<IFileStorageVirtual, ObservedStorage>();
        var moves = ((ObservedStorage)storage).Sources;
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            var prefix = new byte[] { 1, 2, 3 };
            Assert.Equal(200, await Block(http, 'a', prefix));
            var part = Assert.Single(Directory.GetFiles(Stage(root), "*.part"));
            Assert.Equal(200, await Block(http, 'a', new byte[] { 4 }, true, prefix));
            Assert.Equal(part, Assert.Single(moves));
            Assert.False(File.Exists(part));

            moves.Clear();
            var text = Encoding.ASCII.GetBytes(new string('x', 8192));
            Assert.Equal(200, await Block(http, 'b', text, true));
            var archive = Assert.Single(moves);
            Assert.Equal(Stage(root), Path.GetDirectoryName(archive));
            Assert.EndsWith(".part.zip.tmp", archive);
            Assert.False(File.Exists(archive));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            using var result = new MemoryStream();
            await new FileStorageRestService(endpoint).WriteToStreamAsync(new string('b', 40), null, result);
            Assert.Equal(text, result.ToArray());
        }, root, storage);
    });

    [Fact]
    public Task HttpStartupDiscardsOrphansAndTruncatedSessions() => WithUploadRoot(async root =>
    {
        byte[] prefix = { 1, 2, 3 };
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', prefix));
        }, root);
        await File.WriteAllBytesAsync(Directory.GetFiles(Stage(root), "*.part").Single(), new byte[] { 1 });
        string orphan = Path.Combine(Stage(root), new string('B', 64));
        await File.WriteAllBytesAsync(orphan + ".part", new byte[100]);
        await File.WriteAllTextAsync(orphan + ".json", "invalid");
        string unrelated = Path.Combine(Stage(root), "other.part");
        await File.WriteAllTextAsync(unrelated, "preserve");
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(409, await Block(http, 'a', prefix, true, prefix));
            Assert.False(File.Exists(orphan + ".part"));
            Assert.Equal("preserve", await File.ReadAllTextAsync(unrelated));
            Assert.Equal(200, await Block(http, 'b', new byte[5], true));
        }, root);
    }, quota: 5);

    private static async Task WithUploadRoot(Func<string, Task> run, long quota = 134217728)
    {
        const string variable = "FILESTORAGE_HttpUploadTempBytes";
        string old = Environment.GetEnvironmentVariable(variable);
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable(variable, quota.ToString());
            await run(root);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, old);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static string Stage(string root) => Path.Combine(root, ".fs-http-v1");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HttpRestartResumesAndReplaysReceipt(bool folder) => WithUploadRoot(async root =>
    {
        const int block = 8388608;
        var bytes = new byte[block * 2 + 19];
        new Random(15).NextBytes(bytes);
        string id = new string('a', 40);
        using var handler = new Interrupt();
        async Task Upload(CancellationToken token)
        {
            await WithHttp(async endpoint =>
            {
                using var input = new MemoryStream(bytes);
                if (folder)
                    await new FolderStorageRestService(endpoint, handler).WriteAsync("dir", id, "docs", input, "restart", token);
                else await new FileStorageRestService(endpoint, handler).SaveBytesAsync(id, "docs", input, "restart", token);
            }, root);
        }
        using var stop = new CancellationTokenSource();
        handler.OnAccepted = n => { if (n == 2) { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Upload(stop.Token));
        var part = Assert.Single(Directory.GetFiles(Stage(root), "*.part"));
        Assert.Equal(block * 2, new FileInfo(part).Length);
        // Simulate process loss in the middle of writing the next block and checkpoint.
        await File.AppendAllTextAsync(part, "unconfirmed");
        await File.WriteAllTextAsync(Path.ChangeExtension(part, ".new"), "{");
        await File.WriteAllTextAsync(part + ".zip.tmp", "partial archive");
        await Upload(default);
        Assert.Equal(new long[] { 0, block, 0, block * 2 }, handler.Offsets);
        Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
        Assert.Empty(Directory.GetFiles(Stage(root), "*.new"));
        Assert.Empty(Directory.GetFiles(Stage(root), "*.tmp"));
        Assert.Empty(Directory.GetFiles(Stage(root), "*.json"));
        Assert.Single(Directory.GetFiles(Stage(root), "*.done"));
        await WithHttp(async endpoint =>
        {
            using var output = new MemoryStream();
            if (folder)
                await new FolderStorageRestService(endpoint).ReadAsync("dir", id, "docs", output);
            else await new FileStorageRestService(endpoint).WriteToStreamAsync(id, "docs", output);
            Assert.True(bytes.AsSpan().SequenceEqual(output.ToArray()));
            // Publish a newer version, then replay the previous session after a restart.
            var replacement = new byte[] { 7 };
            if (folder) new FolderStorageRestService(endpoint).Write("dir", id, "docs", replacement, "new");
            else new FileStorageRestService(endpoint).SaveBytes(id, replacement, "docs", "new");
        }, root);
        await Upload(default);
        Assert.Equal(new long[] { 0, block, 0, block * 2, 0 }, handler.Offsets);
        await WithHttp(endpoint =>
        {
            long length = folder ? new FolderStorageRestService(endpoint).GetSize("dir", id, "docs")
                : new FileStorageRestService(endpoint).GetSize(id, "docs");
            Assert.Equal(1, length);
            return Task.CompletedTask;
        }, root);
    });

    private static async Task<int> Block(HttpClient http, char key, byte[] data, bool final = false, byte[] prefix = null)
    {
        string digest = Convert.ToHexString(SHA256.HashData(data));
        string previous = prefix == null ? "" : Convert.ToHexString(SHA256.HashData(
            Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(prefix)))));
        using var body = new ByteArrayContent(data);
        body.Headers.ContentType = new("application/octet-stream");
        using var result = await http.PostAsync($"api/v1/filestorage/upload-block?id={new string(key, 40)}&session={new string(key, 64)}&offset={prefix?.Length ?? 0}&final={final}&sha256={digest}&previous={previous}", body);
        return (int)result.StatusCode;
    }

    [Fact]
    public Task HttpDiskQuotaCountsReservationsAndRestoredFiles() => WithUploadRoot(async root =>
    {
        byte[] prefix = { 1, 2, 3 };
        char accepted = 'a';
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            int[] codes = await Task.WhenAll(Block(http, 'a', prefix), Block(http, 'b', prefix));
            Assert.Equal(new[] { 200, 507 }, codes.OrderBy(c => c));
            if (codes[1] == 200) accepted = 'b';
            Assert.Equal(3, new FileInfo(Assert.Single(Directory.GetFiles(Stage(root), "*.part"))).Length);
        }, root);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(507, await Block(http, accepted, prefix, true, prefix));
            Assert.Equal(200, await Block(http, accepted, new byte[] { 4, 5 }, true, prefix));
            Assert.Equal(200, await Block(http, 'c', new byte[5], true));
            var files = new FileStorageRestService(endpoint);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, files.GetBytes(new string(accepted, 40), 0, 5, null));
        }, root);
    }, quota: 5);

    [Fact]
    public Task HttpCorruptPrefixNeverPublished() => WithUploadRoot(async root =>
    {
        byte[] prefix = { 1, 2, 3 };
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', prefix));
        }, root);
        var part = Assert.Single(Directory.GetFiles(Stage(root), "*.part"));
        await File.WriteAllBytesAsync(part, new byte[3]);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(422, await Block(http, 'a', prefix, true, prefix));
            Assert.False(File.Exists(part));
            Assert.False(new FileStorageRestService(endpoint).Exists(new string('a', 40), null));
        }, root);
    });

    [Fact]
    public Task HttpArchiveReservationRejectedBeforeCompression() => WithUploadRoot(async root =>
    {
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            var text = Encoding.ASCII.GetBytes(new string('x', 8192));
            Assert.Equal(507, await Block(http, 'a', text, true));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.part"));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.tmp"));
            Assert.Equal(200, await Block(http, 'b', new byte[10], true));
        }, root);
    }, quota: 8192);
}
