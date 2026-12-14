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

Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadSingleMiB", "1");
Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadBlockMiB", "1");
using var probe = new Probe();
if (args.Length == 0 || args[0] != "--server")
{
    if (args.Length is < 3 or > 4 || args.Length == 4 && args[3] != "--alternate")
        throw new ArgumentException("Expected seconds clients postLimit [--alternate]");
    using var trace = Environment.GetEnvironmentVariable("FS38_TRACE_HTTP") == "1"
        ? DiagnosticListener.AllListeners.Subscribe(new HttpTrace()) : null;
    await Load.Run(probe, int.Parse(args[0]), int.Parse(args[1]), int.Parse(args[2]), args.Length == 4);
    return;
}

Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadSessionSeconds","20");
var root = Path.Combine(AppContext.BaseDirectory, "run-"+Guid.NewGuid().ToString("N"));
try
{
    var settings = new FileStorageSettings(root);
    settings.Connection.Tcp.Address = "127.0.0.1";
    settings.Connection.Tcp.Port = 0;
    var logger = new Logger();
    using var factory = new FileStorageFactory(settings, new FileStorageVirtual(), logger);
    using var folders = new FolderStorageFactory(settings, new FileStorageVirtual(), logger);
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    FileStorageLog Seed(object store)
    {
        var log=(FileStorageLog)store.GetType().GetField("_log",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(store);
        var now=DateTime.UtcNow.AddMinutes(-1);
        for(int i=0;i<100000;i++) log.Write(EventType.FileSave, (1000000+i).ToString("X40"), 1, null);
        log.Flush();
        if(log.GetLast()==null) throw new InvalidDataException();
        return log;
    }
    var logs=new[]{Seed(factory.Get("docs")),Seed(folders.Get("dirs"))};
    int snapshots=0;
    async Task Snapshot()
    {
        foreach(var log in logs)
        {
            var snapshotPath = Path.Combine(log.GetRootLogDir(),"index.snapshot");
            var previous = File.GetLastWriteTimeUtc(snapshotPath);
            var sync=typeof(FileStorageLog).GetField("_syncSave",flags).GetValue(log);
            // Writes alone do not keep the read index resident past its idle timeout.
            if (log.GetLast() == null) throw new InvalidDataException("Empty journal");
            for (int attempt=1; ; attempt++)
            {
                lock(sync)
                {
                    typeof(FileStorageLog).GetField("_snapshotNeeded",flags).SetValue(log,true);
                    typeof(FileStorageLog).GetMethod("Maintain",flags).Invoke(log,null);
                }
                await ((Task)typeof(FileStorageLog).GetField("_snapshotTask",flags).GetValue(log)).WaitAsync(TimeSpan.FromSeconds(30));
                if(File.Exists(snapshotPath) && File.GetLastWriteTimeUtc(snapshotPath)!=previous) break;
                Console.Error.WriteLine($"Snapshot deferred, attempt={attempt}");
                if (attempt >= 3) throw new InvalidDataException("Missing snapshot");
                await Task.Delay(100);
            }
            snapshots++;
        }
    }
    // Keep the configuration watcher outside the changing storage tree.
    var contentRoot = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "stand-config"));
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = contentRoot.FullName });
    builder.Configuration["AllowedHosts"] = "127.0.0.1";
    builder.Logging.ClearProviders();
    builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
    builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.AddFilter((category, level) => category?.Contains("BadRequests") == true || category?.Contains("HostFiltering") == true && level >= LogLevel.Information || level >= LogLevel.Warning);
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
        context.Response.Headers["X-Stand"] = context.TraceIdentifier;
        long begin = Stopwatch.GetTimestamp();
        try { await next(context); }
        catch(Exception e) { Console.Error.WriteLine(e); throw; }
        if(context.Response.StatusCode >= 400) { Interlocked.Increment(ref stats.Failures); Console.Error.WriteLine($"{context.Response.StatusCode} {context.Request.Path}{context.Request.QueryString} length={context.Request.ContentLength}"); }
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

    var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", flags).GetValue(server);
    var connections = (HashSet<TcpClientContainer>)typeof(TcpClientRegistry).GetField("_commands", flags).GetValue(registry);
    var running = server.StartAsync();

    Console.WriteLine($"{app.Urls.Single()} {((System.Net.IPEndPoint)listener.LocalEndpoint).Port}");
    var disk = new DiskProbe();
    using var stop = new CancellationTokenSource();
    var monitoring = disk.Run(root, stop.Token);
    int samples=0;
    try
    {
        while (await Console.In.ReadLineAsync() is string line)
        {
            if(line=="run" && ++samples%2==1) await Snapshot();
            if(line=="cool") { await app.StopAsync(); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
            if (line == "end")
            {
                server.Stop();
                await running.WaitAsync(TimeSpan.FromSeconds(10));
                stop.Cancel();
                await monitoring;
            }
            int open;
            lock (connections) open = connections.Count;
            int temp = line is "done" or "end" or "cool" ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Count(f => f.EndsWith(".part") || f.EndsWith(".tmp")) : -1;
            Console.WriteLine($"{open},{temp},{stats.Post},{stats.Binary},{stats.Range},{stats.Json},{(long)(stats.PostTicks * 1000d/Stopwatch.Frequency)},{probe.Sample()},{Probe.Machine()},{disk.Values},{snapshots},{stats.Failures}");
            if (line == "cool") break;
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
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

sealed class Stats { public long PostTicks; public int Failures, Json, Range, Post, Binary; }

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

