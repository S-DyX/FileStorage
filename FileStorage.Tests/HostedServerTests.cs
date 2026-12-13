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
    [Fact]
    public async Task HostedUploadRoundTripsOverTcpAndServerStops()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var variables = new Dictionary<string, string>
        {
            ["FileStorage__Host"] = "http://127.0.0.1:0",
            ["FILESTORAGE_Connection__Tcp__Address"] = "127.0.0.1",
            ["FILESTORAGE_Connection__Tcp__Port"] = "0",
            ["FILESTORAGE_RootDirectory"] = root
        };
        var old = variables.Keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        try
        {
            foreach (var pair in variables) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            using var host = Api.Host.Program.CreateHostBuilder(Array.Empty<string>()).Build();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await host.StartAsync(timeout.Token);
            try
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
                using var response = await http.PostAsync("/api/v1/FileStorage/upload?name=docs", form, timeout.Token);
                response.EnsureSuccessStatusCode();
                using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                var id = result.RootElement[0].GetProperty("id").GetString();
                using var peer = new Client.TcpFileStorageService(endpoint);
                using var sink = new MemoryStream();
                peer.WriteToStream(id, "docs", sink);
                Assert.True(bytes.SequenceEqual(sink.ToArray()));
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
