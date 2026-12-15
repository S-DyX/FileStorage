using Autofac.Extensions.DependencyInjection;
using FileStorage.Api.Host.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.IO;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;

namespace FileStorage.Api.Host
{
	public class Program
	{
		public static void Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--healthcheck")
            {
                Environment.ExitCode = StorageHealth.CheckContainer().GetAwaiter().GetResult();
                return;
            }
            var build = CreateHostBuilder(args).Build();
            Startup.Factory = build.Services;
			build.Run();
        }

		public static IHostBuilder CreateHostBuilder(string[] args)
		{
			// Only the listening URL uses this one-time bootstrap configuration.
			// The default host builder owns the live configuration and its watcher.
			var bootstrap = new ConfigurationBuilder().SetBasePath(Directory.GetCurrentDirectory())
				.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
				.AddEnvironmentVariables()
				.Build();
			string url;
			using (bootstrap as IDisposable)
				url = bootstrap["FileStorage:Host"];
			return Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder(args)
						 .UseServiceProviderFactory(new AutofacServiceProviderFactory())
						 .ConfigureLogging(logging =>
						 {
							 logging.ClearProviders();
							 logging.SetMinimumLevel(LogLevel.Trace);
							 logging.AddNLog();

						 })
						 .ConfigureWebHostDefaults(webBuilder =>
						 {
							 webBuilder.ConfigureServices(ReloadableHostFilter.Install)
							 .UseUrls(url)
							 .UseStartup<Startup>();
						 });
		}
	}

}
