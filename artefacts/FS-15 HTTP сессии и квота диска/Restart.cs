using FileStorage.Contracts.Rest.Impl.FileStorage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.WebUtilities;
using Service.Registry.Common.Entities;
using System.Diagnostics;
using System.Reflection;

// Deliberately exit only our first child process, without running host shutdown.
internal static class Restart
{
    internal static async Task Run(string[] args)
    {
        if (args.Length == 1)
        {
            string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                foreach (string phase in new[] { "interrupt", "resume" })
                {
                    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                        WorkingDirectory = root, ArgumentList = { Assembly.GetExecutingAssembly().Location, "--restart", phase } };
                    start.Environment["FileStorage__Host"] = "http://127.0.0.1:0";
                    start.Environment["FILESTORAGE_Connection__Tcp__Address"] = "127.0.0.1";
                    start.Environment["FILESTORAGE_Connection__Tcp__Port"] = "0";
                    start.Environment["FILESTORAGE_RootDirectory"] = root;
                    using var child = Process.Start(start);
                    string line;
                    while ((line = await child.StandardOutput.ReadLineAsync()) != null)
                        if (line.StartsWith("accepted_offset=") || line.StartsWith("verified=")) Console.WriteLine(line);
                    await child.WaitForExitAsync();
                    if (child.ExitCode != 0) throw new Exception($"Child {phase} failed with {child.ExitCode}");
                    var parts = Directory.GetFiles(Path.Combine(root, ".fs-http-v1"), "*.part");
                    if (parts.Length != (phase == "interrupt" ? 1 : 0)) throw new Exception("Staging mismatch");
                    Console.WriteLine($"{phase} pid={child.Id} parts={parts.Length}");
                }
            }
            finally { Directory.Delete(root, true); }
            return;
        }

        using var host = FileStorage.Api.Host.Program.CreateHostBuilder(Array.Empty<string>()).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await host.StartAsync(timeout.Token);
        var url = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
        var endpoint = new RestClientResponseSettings { Host = url };
        using var observer = new Observer(args[1] == "interrupt");
        var data = new byte[17 * 1048576];
        new Random(15).NextBytes(data);
        var id = new string('a', 40);
        using var input = new MemoryStream(data);
        await new FileStorageRestService(endpoint, observer).SaveBytesAsync(id, "docs", input, "restart", timeout.Token);
        if (!observer.Offsets.SequenceEqual(new long[] { 0, 16777216 })) throw new Exception("Incorrect resume offset");
        using var output = new MemoryStream();
        await new FileStorageRestService(endpoint).WriteToStreamAsync(id, "docs", output, timeout.Token);
        if (!data.AsSpan().SequenceEqual(output.ToArray())) throw new InvalidDataException("Mismatch");
        Console.WriteLine($"verified={data.Length}");
        await host.StopAsync(timeout.Token);
    }

    private sealed class Observer : DelegatingHandler, IHttpClientFactory
    {
        internal readonly List<long> Offsets = new();
        private readonly bool _interrupt;
        public Observer(bool interrupt) : base(new SocketsHttpHandler()) => _interrupt = interrupt;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            var offset = long.Parse(QueryHelpers.ParseQuery(request.RequestUri.Query)["offset"]);
            Offsets.Add(offset);
            Console.WriteLine($"accepted_offset={offset}");
            if (_interrupt && Offsets.Count == 2) Environment.Exit(0);
            return response;
        }
    }
}
