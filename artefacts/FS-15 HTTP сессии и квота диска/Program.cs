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

using System.Security.Cryptography;

if (args.FirstOrDefault() == "--restart")
{
    await Restart.Run(args);
    return;
}

int duration = args.Length > 0 ? int.Parse(args[0]) : 600;
Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadSessionSeconds", "20");
Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadTempBytes", "67108864");
var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
try
{
    var settings = new FileStorageSettings(root);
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
    int requests = 0;
    int current = 0, peak = 0;
    object gate = new();
    app.Use(async (context, next) =>
    {
        if (context.Request.Method != "POST") { await next(context); return; }
        lock (gate) { requests++; peak = Math.Max(peak, ++current); }

        try { await next(context); }
        finally { lock (gate) current--; }
    });
    app.MapControllers();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    var endpoint = new RestClientResponseSettings { Host = app.Urls.Single() };
    var files = new FileStorageRestService(endpoint);
    var dirs = new FolderStorageRestService(endpoint);
    var stage = Path.Combine(root, ".fs-http-v1");
    var data = Enumerable.Range(1, 512).Select(i =>
    {
        var bytes = new byte[65536];
        new Random(i).NextBytes(bytes);
        return bytes;
    }).ToArray();
    var outputs = data.Select(x => new MemoryStream(x.Length)).ToArray();
    var large = new byte[17 * 1048576];
    new Random(11).NextBytes(large);
    using var bigOutput = new MemoryStream(large.Length);
    using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(duration + 240));
    var token = deadline.Token;
    int round = 0, verified = 0, multi = 0;
    using var process = Process.GetCurrentProcess();
    var timer = Stopwatch.StartNew();
    Console.WriteLine("phase,seconds,rounds,verified,multi,posts,peak,heap,private,working_set,threads,pool,handles,parts,bytes,receipts,allocated,gen2");
    void Sample(string phase)
    {
        var parts = Directory.GetFiles(stage, "*.part");
        long bytes = parts.Sum(x => new FileInfo(x).Length);
        int receipts = Directory.GetFiles(stage, "*.done").Length;
        if (Directory.GetFiles(stage, "*.json").Length != parts.Length ||
            Directory.GetFiles(stage, "*.new").Any() || Directory.GetFiles(stage, "*.tmp").Any() ||
            bytes > 67108864 || current != 0 || phase == "drained" && (parts.Length + receipts > 0))
            throw new Exception("Staging area did not drain");
        long heap = GC.GetTotalMemory(true);
        process.Refresh();
        Console.WriteLine(FormattableString.Invariant($"{phase},{timer.Elapsed.TotalSeconds:F2},{round},{verified},{multi},{requests},{peak},{heap},{process.PrivateMemorySize64},{process.WorkingSet64},{process.Threads.Count},{ThreadPool.ThreadCount},{process.HandleCount},{parts.Length},{bytes},{receipts},{GC.GetTotalAllocatedBytes(true)},{GC.CollectionCount(2)}"));
    }
    async Task Round()
    {
        round++;
        await Task.WhenAll(data.Select(async (bytes, i) =>
        {
            string id = (i + 1).ToString("X40");
            BitConverter.TryWriteBytes(bytes.AsSpan(), round);
            using var input = new MemoryStream(bytes, false);
            var sink = outputs[i];
            sink.SetLength(0);
            if (i % 2 == 0)
            {
                await files.SaveBytesAsync(id, "docs", input, cancellationToken: token);
                await files.WriteToStreamAsync(id, "docs", sink, token);
            }
            else
            {
                await dirs.WriteAsync("test", id, "folders", input, cancellationToken: token);
                await dirs.ReadAsync("test", id, "folders", sink, token);
            }
            if (!bytes.AsSpan().SequenceEqual(sink.GetBuffer().AsSpan(0, (int)sink.Length)))
                throw new InvalidDataException($"Mismatch {id}");
            Interlocked.Increment(ref verified);
        })).WaitAsync(TimeSpan.FromSeconds(90), token);
        if (round % 5 == 0)
        {
            BitConverter.TryWriteBytes(large.AsSpan(), round);
            using var source = new MemoryStream(large);
            string id = new string('b', 40);
            await files.SaveBytesAsync(id, "docs", source, cancellationToken: token);
            bigOutput.SetLength(0);
            await files.WriteToStreamAsync(id, "docs", bigOutput, token);
            if (!large.AsSpan().SequenceEqual(bigOutput.GetBuffer().AsSpan(0, (int)bigOutput.Length)))
                throw new InvalidDataException("Multi-block mismatch");
            multi++;
        }
        // Abandon an acknowledged prefix and let the normal TTL sweep reclaim it.
        var hash = Convert.ToHexString(SHA256.HashData(data[0]));
        using var content = new ByteArrayContent(data[0]);
        content.Headers.ContentType = new("application/octet-stream");
        using var response = await http.PostAsync($"api/v1/filestorage/upload-block?id={new string('c',40)}&session={hash}&offset=0&final=false&sha256={hash}", content, token);
        response.EnsureSuccessStatusCode();
    }
    await Round();
    timer.Restart();
    Sample("warm");
    double next = 10;
    while (timer.Elapsed.TotalSeconds < duration)
    {
        await Round();
        if (timer.Elapsed.TotalSeconds >= next)
        {
            Sample("active");
            next += 10;
        }
    }
    Sample("end");
    for (int i = 0; i < 50 && Directory.GetFiles(stage).Length > 1; i++) await Task.Delay(1000, token);
    Sample("drained");
    foreach (var sink in outputs) sink.Dispose();
    await app.StopAsync();
    Sample("stopped");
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
