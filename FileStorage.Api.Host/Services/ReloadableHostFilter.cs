using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    // .NET 6 invalidates the middleware's cached allowlist in place on reload.
    // Keep requests on a single version, including during the first use of a new list.
    internal sealed class ReloadableHostFilter : IStartupFilter
    {
        internal static void Install(IServiceCollection services)
        {
            // Keep the framework filter's position relative to forwarded headers.
            for (int i = 0; i < services.Count; i++)
            {
                var service = services[i];
                if (service.ServiceType != typeof(IStartupFilter) ||
                    service.ImplementationType?.FullName != "Microsoft.AspNetCore.HostFilteringStartupFilter")
                    continue;
                services[i] = ServiceDescriptor.Singleton<IStartupFilter>(new ReloadableHostFilter());
                return;
            }
            throw new InvalidOperationException("Expected ASP.NET Core 6 host filtering registration.");
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var options = app.ApplicationServices.GetRequiredService<IOptionsMonitor<HostFilteringOptions>>();
            var logger = app.ApplicationServices.GetRequiredService<ILogger<HostFilteringMiddleware>>();
            app.Use(inner => new Pipeline(options, logger, inner).Invoke);
            next(app);
        };

        private sealed class Pipeline
        {
            private readonly IOptionsMonitor<HostFilteringOptions> _options;
            private readonly ILogger<HostFilteringMiddleware> _logger;
            private readonly RequestDelegate _next;
            private readonly object _sync = new();
            private volatile Snapshot _current;

            internal Pipeline(IOptionsMonitor<HostFilteringOptions> options, ILogger<HostFilteringMiddleware> logger, RequestDelegate next)
            {
                _options = options;
                _logger = logger;
                _next = next;
            }

            internal Task Invoke(HttpContext context)
            {
                var snapshot = _current;
                if (snapshot == null || !ReferenceEquals(snapshot.CurrentValue, _options.CurrentValue))
                {
                    lock (_sync)
                    {
                        var latest = _options.CurrentValue;
                        snapshot = _current;
                        if (snapshot == null || !ReferenceEquals(snapshot.CurrentValue, latest))
                            _current = snapshot = new Snapshot(latest, _logger, _next);
                    }
                }
                return snapshot.Middleware.Invoke(context);
            }
        }

        // The framework still owns host parsing, wildcard matching and error responses.
        private sealed class Snapshot : IOptionsMonitor<HostFilteringOptions>
        {
            public HostFilteringOptions CurrentValue { get; }
            internal HostFilteringMiddleware Middleware { get; }

            internal Snapshot(HostFilteringOptions value, ILogger<HostFilteringMiddleware> logger, RequestDelegate next)
            {
                CurrentValue = value;
                Middleware = new HostFilteringMiddleware(next, logger, this);
            }

            public HostFilteringOptions Get(string name) => CurrentValue;
            public IDisposable OnChange(Action<HostFilteringOptions, string> listener) => null;
        }
    }
}
