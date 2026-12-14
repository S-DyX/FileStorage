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

if (args.Contains("--memory") || args.Contains("--windows"))
{
    await MemoryProbe.Run(args.Contains("--windows"));
    return;
}
bool mixed = args.Contains("--mixed");
if (mixed) Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadSessionSeconds", "20");
var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
try
{
    var settings = new FileStorageSettings(root);
    settings.Connection.Tcp.Port = 0;
    var logger = new Logger();
    using var factory = new FileStorageFactory(settings, new FileStorageVirtual(), logger);
    using var folders = new FolderStorageFactory(settings, new FileStorageVirtual(), logger);
    if (args.Contains("--server"))
    {
        await MemoryProbe.Serve(settings, factory, folders, logger);
        return;
    }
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
    var stats = new Stats();
    app.Use(async (context, next) =>
    {
        long begin = Stopwatch.GetTimestamp();
        await next(context);
        if (context.Request.Method == "POST")
            Interlocked.Add(ref stats.PostTicks, Stopwatch.GetTimestamp() - begin);
        if (context.Request.ContentType == "application/octet-stream") Interlocked.Increment(ref stats.Binary);
        if (context.Request.Method == "POST") Interlocked.Increment(ref stats.Post);
        if (context.Response.StatusCode == 206) Interlocked.Increment(ref stats.Range);
        if (context.Request.Path.Value.EndsWith("/getbytes")) Interlocked.Increment(ref stats.Json);
    });
    app.MapControllers();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    var endpoint = new RestClientResponseSettings { Host = app.Urls.Single() };
    var files = new FileStorageRestService(endpoint);
    var dirs = new FolderStorageRestService(endpoint);
    await Load.Run(app, settings, factory, folders, logger, files, dirs, stats, root, int.Parse(args[1]), int.Parse(args[2]), args.Length > 3 ? int.Parse(args[3]) : 12);
    await app.StopAsync();
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

sealed class Stats { public long PostTicks; public int Json, Range, Post, Binary; }

sealed class Logger : ILocalLogger
{
    public bool IsDebugEnabled => false;
    public bool IsInfoEnabled => false;
    public bool IsWarnEnabled => false;
    public void Info(object message) { }
    public void Debug(object message) { }
    public void Error(string message, Exception ex) => Console.Error.WriteLine(ex);
    public void Error(string message) => Console.Error.WriteLine(message);
    public void ErrorFormat(string format, params object[] args) => Console.Error.WriteLine(format, args);
}
