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

if (args.SequenceEqual(new[] { "--receipt" }))
{
    string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
    try
    {
        foreach (var phase in new[] { "interrupt", "replay" })
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { typeof(Program).Assembly.Location, "--receipt", phase, directory }
            };
            using var child = Process.Start(start);
            await child.WaitForExitAsync();
            if (child.ExitCode != 0) throw new Exception($"Child {phase} failed with {child.ExitCode}");
            Console.WriteLine($"{phase} pid={child.Id} success");
        }
    }
    finally { Directory.Delete(directory, true); }
    return;
}
bool recovery = args.Length == 3 && args[0] == "--receipt";
bool stress = args.Contains("--large");
var root = recovery ? args[2] : Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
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
        catch (Exception ex) { Console.Error.WriteLine($"offset={context.Request.Query["offset"]} {ex}"); throw; }
        finally { lock (gate) current--; }
    });
    app.MapControllers();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    var endpoint = new RestClientResponseSettings { Host = app.Urls.Single() };
    var files = new FileStorageRestService(endpoint);
    var id = new string('a', 40);
    if (recovery)
    {
        var original = new byte[65536];
        new Random(16).NextBytes(original);
        if (args[1] == "interrupt")
        {
            await files.SaveBytesAsync(id, "bench", new MemoryStream(original), "lost-response");
            Environment.Exit(0); // Deliberately skip host disposal in this child only.
        }
        byte[] replacement = { 7, 8, 9 };
        await files.SaveBytesAsync(id, "bench", new MemoryStream(replacement), "new-version");
        await files.SaveBytesAsync(id, "bench", new MemoryStream(original), "lost-response");
        using var output = new MemoryStream();
        await files.WriteToStreamAsync(id, "bench", output);
        if (!replacement.SequenceEqual(output.ToArray())) throw new Exception("Stale replay replaced the new file");
        await app.StopAsync();
        return;
    }
    Console.WriteLine("operation,bytes,iterations,posts,peak,ms,allocated_bytes,gen2");
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    foreach (var size in stress ? new[] { 100 * 1048576 } : new[] { 65536, 4194304, 100 * 1048576 })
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
        int n = stress ? 30 : size == 65536 ? 48 : size == 4194304 ? 4 : 1;
        int blocks = size <= 16777216 ? 1 : (size + 8388607) / 8388608;
        GC.Collect();
        int gen = GC.CollectionCount(2);
        peak = requests = 0;
        long allocated = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            Upload();
            if (stress)
            {
                output.SetLength(0);
                await files.WriteToStreamAsync(id, "bench", output, deadline.Token);
                if (!data.AsSpan().SequenceEqual(output.GetBuffer().AsSpan(0, (int)output.Length)))
                    throw new InvalidDataException("Mismatch");
            }
        }
        sw.Stop();
        if (requests < n * blocks) throw new Exception($"POST count {requests}");
        Console.WriteLine(FormattableString.Invariant($"save,{size},{n},{requests},{peak},{sw.Elapsed.TotalMilliseconds:F2},{GC.GetTotalAllocatedBytes(true)-allocated},{GC.CollectionCount(2)-gen}"));
        output.SetLength(0);
        await files.WriteToStreamAsync(id, "bench", output, deadline.Token);
        if (!data.AsSpan().SequenceEqual(output.ToArray())) throw new InvalidDataException("Mismatch");
    }
    if (stress) { await app.StopAsync(); return; }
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
finally { if (!recovery && Directory.Exists(root)) Directory.Delete(root, true); }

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
