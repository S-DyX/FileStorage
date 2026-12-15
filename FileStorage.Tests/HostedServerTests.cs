using Microsoft.Extensions.Configuration;
using FileStorage.Api.Host.Services;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;
using Client = FileStorage.Contracts.Rest.Impl.FileStorage;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Theory]
    [InlineData(0L, HttpStatusCode.OK)]
    [InlineData(long.MaxValue, HttpStatusCode.ServiceUnavailable)]
    public async Task HostedHealthChecksSeparateLivenessFromStorage(long minimum, HttpStatusCode expected)
    {
        const string key = "Health__MinimumFreeBytes";
        var old = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, minimum.ToString());
            await WithHostedServer(async (host, timeout) =>
            {
                var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
                using var http = new HttpClient { BaseAddress = new Uri(address) };
                Assert.Equal("Healthy", await http.GetStringAsync("/health/live", timeout));
                foreach (string route in new[] { "storage", "ready" })
                {
                    using var response = await http.GetAsync("/health/" + route, timeout);
                    Assert.Equal(expected, response.StatusCode);
                    Assert.True(response.Headers.CacheControl.NoStore);
                    Assert.Equal(minimum == 0 ? "Healthy" : "Unhealthy", await response.Content.ReadAsStringAsync(timeout));
                }
                Assert.Empty(Directory.GetFiles(Environment.GetEnvironmentVariable("FILESTORAGE_RootDirectory"), ".health-*"));
            });
        }
        finally { Environment.SetEnvironmentVariable(key, old); }
    }

    [Fact]
    public Task HostedUploadRoundTripsOverTcpAndServerStops() => WithHostedServer(async (host, timeout) =>
    {
        var server = host.Services.GetRequiredService<TcpCommandServer>();
        var socket = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", Private).GetValue(server);
        var endpoint = new Service.Registry.Common.Entities.TcpClientResponseSettings
            { Address = "127.0.0.1", Port = ((IPEndPoint)socket.LocalEndpoint).Port };
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        using var form = new MultipartFormDataContent();
        var bytes = new byte[131075];
        new Random(11).NextBytes(bytes);
        form.Add(new ByteArrayContent(bytes), "files", "test.bin");
        using var response = await http.PostAsync("/api/v1/FileStorage/upload?name=docs", form, timeout);
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout));
        var id = result.RootElement[0].GetProperty("id").GetString();
        using var peer = new Client.TcpFileStorageService(endpoint);
        using var sink = new MemoryStream();
        peer.WriteToStream(id, "docs", sink);
        Assert.True(bytes.SequenceEqual(sink.ToArray()));
    });

    [Fact]
    public Task HostFilterTracksReloadAndPreservesDeniedHosts() => WithHostedServer(async (host, timeout) =>
    {
        var config = (IConfigurationRoot)host.Services.GetRequiredService<IConfiguration>();
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        async Task Check(string name, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/fs40-missing");
            request.Headers.Host = name;
            using var response = await http.SendAsync(request, timeout);
            Assert.Equal(expected, response.StatusCode);
        }

        config["AllowedHosts"] = "127.0.0.1;*.example.test";
        config.Reload();
        Assert.Equal("127.0.0.1;*.example.test", config["AllowedHosts"]);
        await Check(http.BaseAddress.Authority, HttpStatusCode.NotFound);
        await Check("a.example.test", HttpStatusCode.NotFound);
        await Check("example.test", HttpStatusCode.BadRequest);
        await Check("other.invalid", HttpStatusCode.BadRequest);
        config["AllowedHosts"] = "localhost";
        config.Reload();
        await Check(http.BaseAddress.Authority, HttpStatusCode.BadRequest);
        await Check("localhost:5000", HttpStatusCode.NotFound);
        config["AllowedHosts"] = "*";
        config.Reload();
        await Check(http.BaseAddress.Authority, HttpStatusCode.NotFound);
    });

    [Fact]
    public Task UploadSweepStopsWhenEmptyAndRearmsOnNextSession() => WithHostedServer(async (host, timeout) =>
    {
        var sessions = host.Services.GetRequiredService<HttpUploadSessions>();
        var field = typeof(HttpUploadSessions).GetField("_sweepScheduled", Private);
        var sync = typeof(HttpUploadSessions).GetField("_sessions", Private).GetValue(sessions);
        bool Scheduled() { lock (sync) return (bool)field.GetValue(sessions); }
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        Assert.False(Scheduled());
        foreach (char key in "ab")
        {
            Assert.Equal(200, await Block(http, key, new byte[] { 1 }));
            Assert.True(Scheduled());
            while (Scheduled()) await Task.Delay(50, timeout);
        }
    }, shortTtl: true);

    private static async Task WithHostedServer(Func<IHost, CancellationToken, Task> test, bool shortTtl = false)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var variables = new Dictionary<string, string>
        {
            ["FileStorage__Host"] = "http://127.0.0.1:0",
            ["FILESTORAGE_Connection__Tcp__Address"] = "127.0.0.1",
            ["FILESTORAGE_Connection__Tcp__Port"] = "0",
            ["FILESTORAGE_RootDirectory"] = root
        };
        if (shortTtl) variables["FILESTORAGE_HttpUploadSessionSeconds"] = "1";
        var old = variables.Keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        try
        {
            foreach (var pair in variables) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            using var host = Api.Host.Program.CreateHostBuilder(Array.Empty<string>())
                .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection()).Build();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await host.StartAsync(timeout.Token);
            try
            {
                await test(host, timeout.Token);
            }
            finally { await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        }
        finally
        {
            foreach (var pair in old) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
