using Autofac;
using FileStorage.Api.Host.Services;
using FileStorage.Contracts;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using FileStorage.Core;
using FileStorage.Core.Contracts;
using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Api.Host
{
	public class Startup
	{
		private sealed class TcpWorker : BackgroundService
		{
			private readonly TcpCommandServer _server;
			private readonly StorageHealth _health;
			public TcpWorker(TcpCommandServer server, StorageHealth health) => (_server, _health) = (server, health);

			protected override async Task ExecuteAsync(CancellationToken stoppingToken)
			{
				var running = _server.StartAsync();
				using var registration = stoppingToken.Register(_server.Stop);
				_health.Listening = !running.IsCompleted;
				try { await running.ConfigureAwait(false); }
				finally { _health.Listening = false; }
			}
		}
		public static IServiceProvider Factory;
		public Startup(IConfiguration configuration)
		{
			Configuration = configuration;
		}

		public IConfiguration Configuration { get; }

		// This method gets called by the runtime. Use this method to add services to the container.
		public void ConfigureServices(IServiceCollection services)
		{
			services.AddControllers();
			services.AddSingleton<StorageHealth>();
			services.AddSingleton<HttpUploadSessions>();
			services.AddHostedService<TcpWorker>();
		}

		public void ConfigureContainer(ContainerBuilder builder)
		{

			InitTcpServer(builder);


			builder
				.RegisterType<FolderStorageLocalService>()
				.As<IFolderStorageLocalService>()
				.SingleInstance();

			builder
				.RegisterType<FolderStorageService>()
				.As<IFolderStorageService>()
				.SingleInstance();

			builder
				.RegisterType<FolderStorageFactory>()
				.As<IFolderStorageFactory>()
				.SingleInstance();

			builder
				   .RegisterType<FileStorageLocalService>()
				   .As<IFileStorageLocalService>()
				   .SingleInstance();

			builder
				.RegisterType<FileStorageService>()
				.As<IFileStorageService>()
				.SingleInstance();

			builder
				.RegisterType<FileStorageFactory>()
				.As<IFileStorageFactory<string>>()
				.SingleInstance();
			builder
				.RegisterType<Cache<byte[]>>()
				.As<ICache<byte[]>>()
				.SingleInstance();
			builder
				.RegisterType<FileStorageSettings>()
				.As<IFileStorageSettings>()
				.SingleInstance();
			builder
				.RegisterType<FileStorageVirtual>()
				.As<IFileStorageVirtual>()
				.SingleInstance();

			builder
				.RegisterType<LoggerFactory>()
				.As<ILoggerFactory>()
				.SingleInstance();
			builder
				.RegisterType<LocalLogger>()
				.As<ILocalLogger>()
				.SingleInstance();
		}

		private static void InitTcpServer(ContainerBuilder builder)
		{
			builder
				.RegisterType<MessageProcessingService>()
				.As<IMessageProcessingService>()
				.SingleInstance();

			builder
				.RegisterType<TcpClientRegistry>()
				.As<ITcpClientRegistry>()
				.SingleInstance();


			builder
				.RegisterType<TcpCommandServer>()
				.As<TcpCommandServer>()
				.SingleInstance();
		}

		// This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
		public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
		{
			if (env.IsDevelopment())
			{
				app.UseDeveloperExceptionPage();
			}

			app.ApplicationServices.GetRequiredService<HttpUploadSessions>().Initialize(
				app.ApplicationServices.GetRequiredService<IFileStorageSettings>().RootDirectory);
			app.UseMiddleware(typeof(RequestLoggingMiddleware));
			app.UseRouting();
			app.UseCors(x => x.AllowAnyHeader().AllowAnyMethod().AllowAnyOrigin());
			app.UseEndpoints(endpoints => { endpoints.MapControllers(); app.ApplicationServices.GetRequiredService<StorageHealth>().Map(endpoints); });
		}
	}
}
