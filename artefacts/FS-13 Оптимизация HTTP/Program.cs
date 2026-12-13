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

var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
try
{
    var settings = new FileStorageSettings(root);
    var logger = new Logger();
    using var factory = new FileStorageFactory(settings, new FileStorageVirtual(), logger);
    using var folders = new FolderStorageFactory(settings, new FileStorageVirtual(), logger);
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddControllers().AddApplicationPart(typeof(FileStorageController).Assembly);
    builder.Services.AddSingleton<IFileStorageFactory<string>>(factory);
    builder.Services.AddSingleton<IFolderStorageFactory>(folders);
    builder.Services.AddSingleton<IFileStorageService>(new FileStorageService(factory, null, settings, logger));
    builder.Services.AddSingleton<IFolderStorageService>(new FolderStorageService(folders, null, settings, logger));
    builder.Services.AddSingleton<IFileStorageLocalService, FileStorageLocalService>();
    builder.Services.AddSingleton<IFolderStorageLocalService, FolderStorageLocalService>();
    await using var app = builder.Build();
    int requests = 0;
    app.Use(async (context, next) => { Interlocked.Increment(ref requests); await next(context); });
    app.MapControllers();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    var endpoint = new RestClientResponseSettings { Host = app.Urls.Single() };
    var files = new FileStorageRestService(endpoint);
    var dirs = new FolderStorageRestService(endpoint);
    var id = new string('a', 40);
    Console.WriteLine("operation,bytes,iterations,requests,ms,allocated_bytes,gen2");
    foreach (var size in new[] { 65536, 1048576, 4194304 })
    {
        var data = new byte[size];
        new Random(13).NextBytes(data);
        using var output = new MemoryStream(size);
        void Measure(string name, Action op)
        {
            op();
            GC.Collect();
            int gen = GC.CollectionCount(2), start = requests, n = size > 1048576 ? 4 : 12;
            long allocated = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++) op();
            sw.Stop();
            Console.WriteLine(FormattableString.Invariant($"{name},{size},{n},{requests-start},{sw.Elapsed.TotalMilliseconds:F2},{GC.GetTotalAllocatedBytes(true)-allocated},{GC.CollectionCount(2)-gen}"));
        }
        void Read(Action read)
        {
            output.SetLength(0);
            read();
            if (!data.AsSpan().SequenceEqual(output.GetBuffer().AsSpan(0, (int)output.Length)))
                throw new InvalidDataException($"Expected {size}, got {output.Length}");
        }
        Measure("save", () => {
            data[0]++;
            using var source = new MemoryStream(data);
            files.SaveBytes(id, "bench", source, Guid.NewGuid().ToString("N"));
        });
        Measure("file", () => Read(() => files.WriteToStream(id, "bench", output)));
        dirs.Write("folder", "filename", "benchdir", new MemoryStream(data), Guid.NewGuid().ToString("N"));
        Measure("folder", () => Read(() => dirs.Read("folder", "filename", "benchdir", output)));
    }
#if HTTP_ASYNC
    var expected = new byte[1048576];
    new Random(42).NextBytes(expected);
    files.SaveBytes(id, expected, "bench", Guid.NewGuid().ToString("N"));
    var sinks = Enumerable.Range(0, 64).Select(_ => new MemoryStream(expected.Length)).ToArray();
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    async Task Round()
    {
        await Task.WhenAll(sinks.Select(async sink =>
        {
            sink.SetLength(0);
            await files.WriteToStreamAsync(id, "bench", sink, deadline.Token);
            if (!expected.AsSpan().SequenceEqual(sink.GetBuffer().AsSpan(0, (int)sink.Length)))
                throw new InvalidDataException("Parallel read failed");
        }));
    }
    await Round();
    int initial = requests, gen2 = GC.CollectionCount(2);
    long startBytes = GC.GetTotalAllocatedBytes(true);
    var watch = Stopwatch.StartNew();
    for (int i = 0; i < 16; i++) await Round();
    watch.Stop();
    if (requests - initial != 1024) throw new Exception("Unexpected request count");
    Console.WriteLine(FormattableString.Invariant($"parallel64,1048576,1024,{requests-initial},{watch.Elapsed.TotalMilliseconds:F2},{GC.GetTotalAllocatedBytes(true)-startBytes},{GC.CollectionCount(2)-gen2}"));
    foreach (var sink in sinks) sink.Dispose();
#endif
    await app.StopAsync();
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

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
