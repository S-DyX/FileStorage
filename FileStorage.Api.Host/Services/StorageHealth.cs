using FileStorage.Core.Interfaces.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    internal sealed class StorageHealth
    {
        private readonly string _root;
        private readonly long _minimum;
        private readonly IHostApplicationLifetime _host;
        private readonly object _gate = new();
        private Task<bool> _probe;
        private long _expires;
        internal volatile bool Listening;

        public StorageHealth(IFileStorageSettings settings, IConfiguration config, IHostApplicationLifetime host)
        {
            _host = host;
            _root = Path.GetFullPath(settings.RootDirectory);
            _minimum = config.GetValue<long>("Health:MinimumFreeBytes", 1);
            if (_minimum < 0) throw new InvalidOperationException("Health:MinimumFreeBytes must be non-negative.");
        }

        internal void Map(IEndpointRouteBuilder endpoints)
        {
            endpoints.MapGet("/health/live", context => Respond(context, true));
            endpoints.MapGet("/health/storage", async context => await Respond(context, await CheckStorage()));
            endpoints.MapGet("/health/ready", async context => await Respond(context,
                _host.ApplicationStarted.IsCancellationRequested && Listening && await CheckStorage()
                && !_host.ApplicationStopping.IsCancellationRequested));
        }

        private static Task Respond(HttpContext context, bool healthy)
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = healthy ? 200 : 503;
            return context.Response.WriteAsync(healthy ? "Healthy" : "Unhealthy");
        }

        // All callers share one probe. A disconnected client cannot cancel another probe.
        private Task<bool> CheckStorage()
        {
            lock (_gate)
            {
                if (_probe == null || (_probe.IsCompleted && Environment.TickCount64 >= _expires))
                {
                    _expires = Environment.TickCount64 + 5000;
                    _probe = Task.Run(Probe);
                }
                return _probe;
            }
        }

        private bool Probe()
        {
            try
            {
                if (new DriveInfo(_root).AvailableFreeSpace < _minimum) return false;
                string path = Path.Combine(_root, ".health-" + Guid.NewGuid().ToString("N"));
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                file.WriteByte(42);
                file.Position = 0;
                return file.ReadByte() == 42;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        internal static async Task<int> CheckContainer()
        {
            try
            {
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                    { Timeout = TimeSpan.FromSeconds(3) };
                using var response = await client.GetAsync("http://127.0.0.1:11580/health/ready");
                return response.StatusCode == System.Net.HttpStatusCode.OK ? 0 : 1;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return 1; }
        }
    }
}
