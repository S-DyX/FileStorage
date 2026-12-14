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

if (args.Contains("--peak"))
{
    await Peak.Run();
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
        if (context.Request.ContentType == "application/octet-stream") Interlocked.Increment(ref stats.Binary);
        if (context.Request.Method == "POST") Interlocked.Increment(ref stats.Post);
        if (context.Response.StatusCode == 206) Interlocked.Increment(ref stats.Range);
        if (context.Request.Path.Value.EndsWith("/getbytes")) Interlocked.Increment(ref stats.Json);
    });
    app.MapControllers();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    var endpoint = new RestClientResponseSettings { Host = app.Urls.Single() };
    if (args.Contains("--server"))
    {
        Console.WriteLine(endpoint.Host);
        while (Console.ReadLine() == "sample")
            Console.WriteLine($"{GC.GetTotalMemory(true)},{Process.GetCurrentProcess().PrivateMemorySize64}");
        await app.StopAsync();
        return;
    }
    var files = new FileStorageRestService(endpoint);
    var dirs = new FolderStorageRestService(endpoint);
    if (mixed)
    {
        await Load.Run(app, settings, factory, folders, logger, files, dirs, stats, root, int.Parse(args[1]), true);
        await app.StopAsync();
        return;
    }
    var id = new string('a', 40);
    Console.WriteLine("storage,size,n,ms,alloc,json,binary");
    foreach(int size in new[]{1048576,4194304,16777216})
    foreach(bool folder in new[]{false,true})
    {
        var data = new byte[size];
        new Random(18).NextBytes(data);
        void Write(int i)
        {
            BitConverter.TryWriteBytes(data.AsSpan(), i);
            if(folder) dirs.Write("mixed","file","dirs",data,null);
            else files.SaveBytes(id,data,"docs",null);
        }
        for(int i=0;i<4;i++) Write(-1-i);
        int n=size==1048576 ? 40 : size==4194304 ? 12 : 4;
        GC.Collect();
        int posts=stats.Post, binary=stats.Binary;
        long before=GC.GetTotalAllocatedBytes(true);
        var sw=Stopwatch.StartNew();
        for(int i=0;i<n;i++) Write(i);
        sw.Stop();
        long alloc=GC.GetTotalAllocatedBytes(true)-before;
        var check=folder ? dirs.Read("mixed","file",0,size,"dirs") : files.GetBytes(id,0,size,"docs");
        if(!data.SequenceEqual(check)) throw new InvalidDataException();
        int blocks=stats.Binary-binary;
        Console.WriteLine(FormattableString.Invariant($"{(folder ? "folder":"file")},{size},{n},{sw.Elapsed.TotalMilliseconds:F2},{alloc},{stats.Post-posts-blocks},{blocks}"));
    }
    await app.StopAsync();
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

sealed class Stats { public int Json, Range, Post, Binary; }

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
