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

using FileStorage.Contracts.Impl.Connections;
using System.Net.Sockets;
using System.Reflection;

if (args.Length == 1 && args[0] is "--disk" or "--through") { await DiskOnly.Run(args[0]=="--through"); return; }
bool defaults = Environment.GetEnvironmentVariable("FS28_DEFAULT_BLOCKS") == "1";
Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadSingleMiB", defaults ? null : "1");
Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadBlockMiB", defaults ? null : "1");
if (args.Length == 3 && args[0] == "--bulk") { await Bulk.Run(int.Parse(args[1]), int.Parse(args[2])); return; }
using var probe = new Probe();
if (args.Length == 0 || args[0] != "--server")
{
    if (args.Length is < 3 or > 4 || args.Length == 4 && args[3] != "--alternate")
        throw new ArgumentException("Expected seconds clients postLimit [--alternate]");
    await Load.Run(probe, int.Parse(args[0]), int.Parse(args[1]), int.Parse(args[2]), args.Length == 4);
    return;
}

var persistent = Environment.GetEnvironmentVariable("FS28_TEST_ROOT");
using var profile = new Profile();
Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadSessionSeconds", persistent == null ? "20" : "600");
var root = persistent ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
try
{
    var settings = new FileStorageSettings(root);
    settings.Connection.Tcp.Address = "127.0.0.1";
    settings.Connection.Tcp.Port = 0;
    var logger = new Logger();
    bool alternate = args.Contains("--alternate");
    var plain = new ObservedStorage();
    var nested = new ObservedStorage();
    using var factory = new FileStorageFactory(settings, alternate ? plain : new FileStorageVirtual(), logger);
    using var folders = new FolderStorageFactory(settings, alternate ? nested : new FileStorageVirtual(), logger);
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
    Directory.CreateDirectory(root);
    using var registry = new TcpClientRegistry(logger);
    var processor = new MessageProcessingService(registry, folders, app.Services.GetRequiredService<IFolderStorageService>(),
        logger, factory, app.Services.GetRequiredService<IFileStorageService>());
    using var server = new TcpCommandServer(settings, registry, processor, logger);
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", flags).GetValue(server);
    var connections = (HashSet<TcpClientContainer>)typeof(TcpClientRegistry).GetField("_commands", flags).GetValue(registry);
    var running = server.StartAsync();

    Console.WriteLine($"{app.Urls.Single()} {((System.Net.IPEndPoint)listener.LocalEndpoint).Port}");
    var disk = new DiskProbe();
    using var stop = new CancellationTokenSource();
    var monitoring = disk.Run(root, stop.Token);
    try
    {
        while (await Console.In.ReadLineAsync() is string line)
        {
            if (line == "end")
            {
                server.Stop();
                await running.WaitAsync(TimeSpan.FromSeconds(10));
                stop.Cancel();
                await monitoring;
            }
            int open;
            lock (connections) open = connections.Count;
            int temp = line is "done" or "end" ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Count(f => f.EndsWith(".part") || f.EndsWith(".tmp")) : -1;
            Console.WriteLine($"{open},{temp},{stats.Post},{stats.Binary},{stats.Range},{stats.Json},{(long)(stats.PostTicks * 1000d/Stopwatch.Frequency)},{probe.Sample()},{Probe.Machine()},{disk.Values},{Profile.Values()},{plain.Values},{nested.Values}");
            if (line == "end") break;
        }
    }
    finally
    {
        stop.Cancel();
        await monitoring;
        server.Stop();
        await running;
    }
    await app.StopAsync();
}
finally { if (persistent == null && Directory.Exists(root)) Directory.Delete(root, true); }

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

