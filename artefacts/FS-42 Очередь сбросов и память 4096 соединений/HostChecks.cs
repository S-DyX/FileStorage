using Microsoft.Extensions.Configuration;

// Exercise the built-in .NET 6 HostFilteringMiddleware on loopback. No storage is used.
static class HostChecks
{
    private static bool Baseline => Environment.GetEnvironmentVariable("FS40_BASELINE") == "1";

    internal static void Install(WebApplicationBuilder builder)
    {
        if (Baseline) return;
        typeof(FileStorage.Api.Host.Startup).Assembly.GetType("FileStorage.Api.Host.Services.ReloadableHostFilter", true)
            .GetMethod("Install", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Invoke(null, new object[] { builder.Services });
    }

    internal static async Task Run()
    {
        Console.WriteLine("allowed,mode,host,requests,accepted,filtered,unexpected,reloads");
        foreach (var allowed in new[] { "*", "127.0.0.1" })
        {
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "host-config"));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root.FullName });
            builder.Configuration["AllowedHosts"] = allowed;
            builder.Logging.ClearProviders();
            Install(builder);
            await using var app = builder.Build();
            app.Run(context =>
            {
                context.Response.StatusCode = 204;
                context.Response.Headers["X-Endpoint"] = "reached";
                return Task.CompletedTask;
            });
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(15) };
            var config = (IConfigurationRoot)app.Configuration;
            async Task Check(string mode, string host, int perWorker, int workers, bool reload = false)
            {
                int accepted = 0, filtered = 0, unexpected = 0, reloads = 0;
                using var stop = new CancellationTokenSource();
                var changes = reload ? Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        config.Reload();
                        reloads++;
                        await Task.Delay(1);
                    }
                }) : Task.CompletedTask;
                try
                {
                    await Task.WhenAll(Enumerable.Range(0, workers).Select(async _ =>
                    {
                        for (int i=0; i<perWorker; i++)
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Post, "/probe");
                            request.Headers.Host = host;
                            request.Content = new ByteArrayContent(new byte[64]);
                            using var response = await client.SendAsync(request);
                            bool reached = response.Headers.Contains("X-Endpoint");
                            if ((int)response.StatusCode == 204 && reached) Interlocked.Increment(ref accepted);
                            else if ((int)response.StatusCode == 400 && !reached) Interlocked.Increment(ref filtered);
                            else Interlocked.Increment(ref unexpected);
                        }
                    }));
                }
                finally { stop.Cancel(); await changes; }
                Console.WriteLine($"{config["AllowedHosts"]},{mode},{host},{perWorker*workers},{accepted},{filtered},{unexpected},{reloads}");
                if (unexpected != 0 || (reload && reloads == 0)) throw new InvalidDataException(mode);
                bool denied = config["AllowedHosts"] != "*" && host.Split(':')[0] != config["AllowedHosts"];
                if (denied && accepted != 0 || !denied && (!reload || !Baseline) && filtered != 0) throw new InvalidDataException(mode);
            }
            string local = client.BaseAddress.Authority;
            await Check("steady", local, 250, 8);
            await Check("control", "other.invalid", 50, 1);
            await Check("reload", local, 5000, 12, true);
            await Check("settled", local, 250, 8);
            if (allowed != "*")
            {
                await Check("reloadDenied", "other.invalid", 1000, 8, true);
                config["AllowedHosts"] = "localhost";
                config.Reload();
                await Check("changed", local, 50, 1);
                await Check("changed", "localhost", 50, 1);
                config["AllowedHosts"] = allowed;
                config.Reload();
                await Check("restored", local, 50, 1);
            }
            await app.StopAsync();
        }
    }
}
