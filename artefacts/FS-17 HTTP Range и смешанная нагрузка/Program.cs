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
        await next(context);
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
    if (mixed)
    {
        await Load.Run(app, settings, factory, folders, logger, files, dirs, stats, root, int.Parse(args[1]));
        await app.StopAsync();
        return;
    }
    var id = new string('a', 40);
    var data = new byte[4194304];
    new Random(17).NextBytes(data);
    await files.SaveBytesAsync(id, "docs", new MemoryStream(data));
    await dirs.WriteAsync("folder #1", "demo+name", "dirs", new MemoryStream(data));
    Console.WriteLine("storage,bytes,iterations,json,range,ms,allocated_bytes,gen2,body_bytes");
    foreach (var size in new[] { 4096, 65536, 1048576 })
    foreach (bool folder in new[] { false, true })
    {
        void Read(int i)
        {
            int offset = 123 + (i * 17011) % (data.Length - size - 123);
            var result = folder ? dirs.Read("folder #1", "demo+name", offset, size, "dirs")
                : files.GetBytes(id, offset, size, "docs");
            if (!data.AsSpan(offset, size).SequenceEqual(result)) throw new InvalidDataException("Mismatch");
        }
        for (int i = 0; i < 4; i++) Read(i);
        GC.Collect();
        int n = size == 1048576 ? 20 : 100;
        int gen = GC.CollectionCount(2), range = stats.Range, json = stats.Json;
        long before = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) Read(i);
        sw.Stop();
        long allocated = GC.GetTotalAllocatedBytes(true) - before;
        int collections = GC.CollectionCount(2) - gen;
        int ranges = stats.Range - range, legacy = stats.Json - json;
        if (legacy + ranges != n) throw new Exception($"Unexpected counts {legacy}/{ranges}");
        string url = folder ? "folderStorage/" : "filestorage/";
        string query = folder ? $"folderId={"folder #1".GetSha1Hash()}&fileId={"demo+name".GetSha1Hash()}&name=dirs" : $"id={id}&name=docs";
        // Separate probe for the exact response body size at offset 123.
        using var probe = new HttpClient { BaseAddress = new Uri(endpoint.Host + "/api/v1/" + url) };
        if (ranges > 0) probe.DefaultRequestHeaders.Range = new(123, 122 + size);
        var body = await probe.GetByteArrayAsync(ranges > 0 ? $"stream?{query}" : $"getbytes?{query}&offset=123&count={size}");
        Console.WriteLine(FormattableString.Invariant($"{(folder ? "folder" : "file")},{size},{n},{legacy},{ranges},{sw.Elapsed.TotalMilliseconds:F2},{allocated},{collections},{body.Length}"));
    }
    await app.StopAsync();
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

sealed class Stats { public int Json, Range, Post; }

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
