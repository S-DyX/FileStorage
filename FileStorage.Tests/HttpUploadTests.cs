using FileStorage.Core.Contracts;
using FileStorage.Api.Host.Controllers;
using FileStorage.Api.Host.Services;
using FileStorage.Contracts;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using FileStorage.Core;
using FileStorage.Core.Interfaces;
using Service.Registry.Common.Entities;
using System.Diagnostics;

using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private static async Task WithHttp(Func<RestClientResponseSettings, Task> test, string existingRoot = null, IFileStorageVirtual storage = null)
    {
        var root = existingRoot ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new FileStorageSettings(root);
            var logger = new Logger();
            using var factory = new FileStorageFactory(settings, storage ?? new FileStorageVirtual(), logger);
            using var folders = new FolderStorageFactory(settings, new FileStorageVirtual(), logger);
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<HttpUploadSessions>();
            builder.Services.AddControllers().AddApplicationPart(typeof(FileStorageController).Assembly);
            builder.Services.AddSingleton<IFileStorageFactory<string>>(factory);
            builder.Services.AddSingleton<IFolderStorageFactory>(folders);
            builder.Services.AddSingleton<IFileStorageService>(new FileStorageService(factory, null, settings, logger));
            builder.Services.AddSingleton<IFolderStorageService>(new FolderStorageService(folders, null, settings, logger));
            builder.Services.AddSingleton<IFileStorageLocalService, FileStorageLocalService>();
            builder.Services.AddSingleton<IFolderStorageLocalService, FolderStorageLocalService>();
            await using var app = builder.Build();
            if (Environment.GetEnvironmentVariable("FS38_TRACE") is string trace)
                app.Use(async (context, next) =>
                {
                    try { await next(context); }
                    catch (Exception ex) { File.AppendAllText(trace, $"{DateTime.UtcNow:O} {ex.HResult:X8} {ex}{Environment.NewLine}"); throw; }
                });
            app.MapControllers();
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var endpoint = new RestClientResponseSettings { Host = app.Urls.Single() };
            await test(endpoint);
            await app.StopAsync();
        }
        finally { if (existingRoot == null && Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Interrupt : DelegatingHandler, IHttpClientFactory
    {
        public readonly List<long> Offsets = new();
        public Action<int> OnAccepted;
        public Interrupt() : base(new SocketsHttpHandler()) { }
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
            Offsets.Add(long.Parse(query["offset"]));
            var response = await base.SendAsync(request, token);
            try
            {
                if (response.IsSuccessStatusCode) OnAccepted?.Invoke(Offsets.Count);
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }

    [Fact]
    public Task HttpUploadResumesVerifiedPrefixAfterCancellation() => WithHttp(async endpoint =>
    {
        using var cts = new CancellationTokenSource();
        using var handler = new Interrupt();
        var client = new FileStorageRestService(endpoint, handler);
        const int block = 8 * 1024 * 1024;
        var id = new string('a', 40);
        var bytes = new byte[2 * block + 123];
        new Random(14).NextBytes(bytes);
        var files = new FileStorageRestService(endpoint);
        await files.SaveBytesAsync(id, "docs", new MemoryStream(new byte[] { 19 }));
        handler.OnAccepted = n => { if (n == 2) { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); } };
        using var source = new MemoryStream(bytes);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SaveBytesAsync(id, "docs", source, "resume", cts.Token));
        Assert.True(source.CanRead);
        Assert.Equal(1, files.GetSize(id, "docs"));
        bytes[block]++;
        source.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SaveBytesAsync(id, "docs", source, "resume"));
        Assert.Equal(1, files.GetSize(id, "docs"));
        bytes[block]--;
        source.Position = 0;
        await client.SaveBytesAsync(id, "docs", source, "resume");
        Assert.Equal(new long[] { 0, block, 0, 0, 2 * block }, handler.Offsets);
        using var sink = new MemoryStream();
        await files.WriteToStreamAsync(id, "docs", sink);
        Assert.True(bytes.AsSpan().SequenceEqual(sink.ToArray()));
    });

    [Fact]
    public Task HttpUploadLostFinalAckDoesNotPublishTwice() => WithHttp(async endpoint =>
    {
        using var handler = new Interrupt();
        var client = new FileStorageRestService(endpoint, handler);
        var id = new string('b', 40);
        var files = new FileStorageRestService(endpoint);
        handler.OnAccepted = n =>
        {
            if (n != 1) return;
            files.SaveBytes(id, new byte[] { 33 }, "files", "replacement");
            throw new HttpRequestException("Lost response");
        };
        using var source = new MemoryStream(new byte[] { 10, 11, 12 }) { Position = 1 };
        await client.SaveBytesAsync(id, "files", source, "lost");
        Assert.Equal(new long[] { 0, 0 }, handler.Offsets);
        Assert.Equal(new byte[] { 33 }, files.GetBytes(id, 0, 1, "files"));
        Assert.Equal(3, source.Position);
    });

    [Theory]
    [InlineData(8388608, 1)]
    [InlineData(8388609, 2)]
    public Task HttpUploadNonSeekableFolder(int size, int requests) => WithHttp(async endpoint =>
    {
        using var handler = new Interrupt();
        var client = new FolderStorageRestService(endpoint, handler);
        var data = new byte[size];
        new Random(12).NextBytes(data);
        using var input = new AsyncSource(data);
        handler.OnAccepted = n => { if (n == 1) throw new HttpRequestException("Lost response"); };
        await client.WriteAsync("foo", "bar", "a & b", input, "test");
        Assert.Equal(requests + 1, handler.Offsets.Count);
        Assert.True(input.CanRead);
        using var result = new MemoryStream();
        await new FolderStorageRestService(endpoint).ReadAsync("foo", "bar", "a & b", result);
        Assert.True(data.AsSpan().SequenceEqual(result.ToArray()));
    });

    [Fact]
    public Task HttpUploadRejectsCorruptBlocksAndGaps() => WithHttp(async endpoint =>
    {
        var id = new string('c', 40);
        using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
        async Task<HttpStatusCode> Send(long offset, bool final, byte value, byte checksum, string previous)
        {
            var hash = Convert.ToHexString(SHA256.HashData(new[] { checksum }));
            var url = $"api/v1/filestorage/upload-block?id={id}&session={new string('a', 64)}&offset={offset}&final={final}&sha256={hash}&previous={previous}";
            using var content = new ByteArrayContent(new[] { value });
            content.Headers.ContentType = new("application/octet-stream");
            using var response = await http.PostAsync(url, content);
            return response.StatusCode;
        }
        var first = Convert.ToHexString(SHA256.HashData(new byte[] { 1 }));
        var chain = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(first)));
        Assert.Equal(HttpStatusCode.OK, await Send(0, false, 1, 1, ""));
        Assert.Equal(HttpStatusCode.Conflict, await Send(2, true, 2, 2, chain));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(1, true, 3, 2, chain));
        var files = new FileStorageRestService(endpoint);
        Assert.False(files.Exists(id, null));
        Assert.Equal(HttpStatusCode.OK, await Send(1, true, 2, 2, chain));
        Assert.Equal(new byte[] { 1, 2 }, files.GetBytes(id, 0, 2, null));
    });
}

