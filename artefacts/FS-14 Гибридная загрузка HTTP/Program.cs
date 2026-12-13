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

bool timing = args.Contains("--timeouts");
if (timing)
{
    Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadIdleSeconds", "1");
    Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadAckSeconds", "1");
    Environment.SetEnvironmentVariable("FILESTORAGE_HttpUploadSessionSeconds", "3");
}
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
        if (timing && requests == 1) context.Response.OnStarting(() => Task.Delay(2000));
        try { await next(context); }
        finally { lock (gate) current--; }
    });
    app.MapControllers();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    var endpoint = new RestClientResponseSettings { Host = app.Urls.Single() };
    var files = new FileStorageRestService(endpoint);
    if (timing)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var testId = new string('d', 40);
        var bytes = new byte[1024];
        // Delay the first response after publication. Only the retry can complete on time.
        await files.SaveBytesAsync(testId, "ack", new MemoryStream(bytes), "ack", limit.Token);
        if (requests != 2 || files.GetSize(testId, "ack") != bytes.Length)
            throw new Exception("Expected exactly one ACK retry");
        Console.WriteLine("ack_timeout,retry_success,2");
        using var stalled = new Stalled();
        try
        {
            await files.SaveBytesAsync(testId, "stalled", stalled, "stall", limit.Token);
            throw new Exception("Missing input timeout");
        }
        catch (TimeoutException) { Console.WriteLine("idle_timeout,source_cancelled,1"); }
        using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var session = new string('f', 64);
        string previous = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(digest)));
        async Task<int> Post(int offset)
        {
            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("application/octet-stream");
            using var result = await http.PostAsync($"api/v1/filestorage/upload-block?id={testId}&name=ttl&session={session}&offset={offset}&final=false&sha256={digest}&previous={(offset == 0 ? "" : previous)}", content, limit.Token);
            return (int)result.StatusCode;
        }
        if (await Post(0) != 200) throw new Exception("Session did not start");
        await Task.Delay(TimeSpan.FromSeconds(7), limit.Token);
        if (await Post(bytes.Length) != 409 || files.Exists(testId, "ttl"))
            throw new Exception("Session did not expire");
        Console.WriteLine("expired_session,offset_rejected,409");
        await app.StopAsync();
        return;
    }
    var id = new string('a', 40);
    Console.WriteLine("operation,bytes,iterations,posts,peak,ms,allocated_bytes,gen2");
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    foreach (var size in new[] { 65536, 4194304, 16777216, 16777217, 100 * 1048576 })
    {
        var data = new byte[size];
        new Random(14).NextBytes(data);
        using var output = new MemoryStream(size);
        void Upload()
        {
            data[0]++;
            using var input = new MemoryStream(data);
            files.SaveBytes(id, "bench", input, Guid.NewGuid().ToString("N"));
        }
        Upload();
        int n = size == 65536 ? 12 : size == 4194304 ? 4 : 1;
        int blocks = size <= 16777216 ? 1 : (size + 8388607) / 8388608;
        GC.Collect();
        int gen = GC.CollectionCount(2);
        peak = requests = 0;
        long allocated = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) Upload();
        sw.Stop();
        if (requests != n * blocks) throw new Exception($"POST count {requests}");
        Console.WriteLine(FormattableString.Invariant($"save,{size},{n},{requests},{peak},{sw.Elapsed.TotalMilliseconds:F2},{GC.GetTotalAllocatedBytes(true)-allocated},{GC.CollectionCount(2)-gen}"));
        await files.WriteToStreamAsync(id, "bench", output, deadline.Token);
        if (!data.AsSpan().SequenceEqual(output.ToArray())) throw new InvalidDataException("Mismatch");
    }
    const int count = 512;
    var buffers = Enumerable.Range(1, count).Select(i =>
    {
        var b = new byte[65536];
        new Random(i).NextBytes(b);
        return b;
    }).ToArray();
    GC.Collect();
    int gen2 = GC.CollectionCount(2);
    long start = GC.GetTotalAllocatedBytes(true);
    peak = requests = 0;
    var timer = Stopwatch.StartNew();
    await Task.WhenAll(buffers.Select(async (data, i) =>
    {
        using var input = new MemoryStream(data);
        await files.SaveBytesAsync(i.ToString("X40"), "bench", input, cancellationToken: deadline.Token);
    }));
    timer.Stop();
    if (requests != count) throw new Exception($"Expected {count} POSTs, got {requests}");
    Console.WriteLine(FormattableString.Invariant($"parallel,65536,{count},{requests},{peak},{timer.Elapsed.TotalMilliseconds:F2},{GC.GetTotalAllocatedBytes(true)-start},{GC.CollectionCount(2)-gen2}"));
    await Parallel.ForEachAsync(Enumerable.Range(0, count), deadline.Token, async (i, token) =>
    {
        using var output = new MemoryStream();
        await files.WriteToStreamAsync(i.ToString("X40"), "bench", output, token);
        if (!buffers[i].AsSpan().SequenceEqual(output.ToArray())) throw new InvalidDataException($"Mismatch {i}");
    });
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

sealed class Stalled : MemoryStream
{
    public override bool CanSeek => false;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        await Task.Delay(Timeout.Infinite, token);
        return 0;
    }
}
