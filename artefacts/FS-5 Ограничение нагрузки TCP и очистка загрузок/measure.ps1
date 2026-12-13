param([switch]$NoBuild, [switch]$Uploads, [ValidateRange(1,1024)][int]$Clients = 256)
$ErrorActionPreference = 'Stop'
$workspace = $null
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    if (!$NoBuild) {
        dotnet build FileStorage.Tests -c Release -m:1 -p:GeneratePackageOnBuild=false -v:q
        if ($LASTEXITCODE) { throw 'Build failed' }
    }
    $p = Join-Path $env:TEMP ('fs-test-' + [guid]::NewGuid())
$workspace = New-Item $p -ItemType Directory
Copy-Item FileStorage.Tests/bin/Release/net6.0/*.dll -Destination $p
Set-Location $p
'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net6.0</TargetFramework><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><Reference Include="FileStorage.Core"/><Reference Include="Service.Registry"/><Reference Include="FileStorage.Contracts.Impl"/><Reference Include="Newtonsoft.Json"/><Reference Include="FileStorage.Contracts.Rest.Impl"/></ItemGroup></Project>' | Set-Content bench.csproj
@'
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FileStorage.Core;
using FileStorage.Core.Interfaces;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
var settings = new FileStorageSettings(Path.GetFullPath("data"));
settings.Connection.Tcp.Port = 0;
var logger = new Logger();
using var factory = new FileStorageFactory(settings, new FileStorageVirtual(), logger);
var service = new FileStorageService(factory, null, settings, logger);
using var registry = new TcpClientRegistry(logger);
var processor = new MessageProcessingService(registry, null, null, logger, factory, service);
using var server = new TcpCommandServer(settings, registry, processor, logger);
var listener = (TcpListener)typeof(TcpCommandServer).GetField("_serverSocket", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(server);
var running = Task.Run(server.Start);
if (!SpinWait.SpinUntil(() => listener.Server.IsBound, 5000)) throw new TimeoutException();
int count = int.Parse(args[0]);
var peers = new List<TcpClient>();
using var process = Process.GetCurrentProcess();
void Report(string phase)
{
    var heap = GC.GetTotalMemory(true);
    process.Refresh();
    Console.WriteLine($"phase {phase} clients {peers.Count} heap {heap} threads {process.Threads.Count}");
}
var hello = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
    new TcpCommonMessage { RequestId = "hello", Type = TcpMessageType.OpenConnection }).AddHeader();
var first = new byte[8192];
first[0] = (byte)'@';
BitConverter.TryWriteBytes(first.AsSpan(1), 350000);
try
{
    Report("start");
    for (int i = 0; i < count; i++)
    {
        var peer = new TcpClient { ReceiveTimeout = 10000 };
        peers.Add(peer);
        peer.Connect((IPEndPoint)listener.LocalEndpoint);
        var stream = peer.GetStream();
        stream.Write(hello);
        var reader = new TcpFrameReader();
        var buffer = new byte[1024];
        while (true)
        {
            int read = stream.Read(buffer);
            if (read == 0) throw new EndOfStreamException();
            if (reader.Append(buffer, read).Count > 0) break;
        }
    }
    Report("idle");
    if (args.Contains("uploads"))
    {
        // У всех клиентов одинаковое содержимое, но разные ключи. Полезные данные
        // передаются из единственного общего буфера, чтобы не измерять копии клиента.
        var payload = new byte[256 * 1024];
        new Random(7).NextBytes(payload);
        var key = new string('A', 40);
        var frame = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new TcpCommonMessage { RequestId = "write", Type = TcpMessageType.Write,
                WriteCommand = new WriteMessage { FileId = key, Content = payload, IsClose = true } }).AddHeader();
        int at = frame.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(key));
        if (at < 0 || at + 40 > 8192) throw new InvalidDataException();
        for (int i = 0; i < count; i++)
        {
            System.Text.Encoding.ASCII.GetBytes(i.ToString("X40")).CopyTo(frame, at);
            peers[i].GetStream().Write(frame, 0, 8192);
        }
        await Task.Delay(500);
        Report("waiting");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var jobs = peers.Select(async peer =>
        {
            var stream = peer.GetStream();
            await stream.WriteAsync(frame.AsMemory(8192), timeout.Token);
            var reader = new TcpFrameReader();
            var buffer = new byte[1024];
            while (true)
            {
                int n = await stream.ReadAsync(buffer, timeout.Token);
                if (n == 0) throw new EndOfStreamException();
                var replies = reader.Append(buffer, n);
                if (replies.Count == 0) continue;
                var reply = System.Text.Json.JsonSerializer.Deserialize<TcpCommonMessage>(replies.Single());
                if (reply.Type != TcpMessageType.Write || reply.Error != null) throw new IOException("Upload failed");
                break;
            }
        });
        await Task.WhenAll(jobs);
        Report("complete");
        for (int i = 0; i < count; i++)
            if (!File.ReadAllBytes(service.GetFullName(i.ToString("X40"), null)).AsSpan().SequenceEqual(payload))
                throw new InvalidDataException("Content differs");
        if (Directory.EnumerateFiles("data", "*.tmp", SearchOption.AllDirectories).Any())
            throw new Exception("Unfinished upload");
        Console.WriteLine($"verified {count} uploads");
    }
    foreach (var peer in peers) peer.GetStream().Write(first);
    Thread.Sleep(1500);
    Report("partial");
    var sw = Stopwatch.StartNew();
    server.Stop();
    if (!running.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Server shutdown");
    Console.WriteLine($"shutdown {sw.ElapsedMilliseconds}ms");
}
finally { foreach (var peer in peers) peer.Dispose(); }
sealed class Logger:ILocalLogger{
    public bool IsDebugEnabled => false;
    public bool IsInfoEnabled => false;
    public bool IsWarnEnabled => false;
    public void Info(object m) { }
    public void Debug(object m) { }
    public void ErrorFormat(string m, params object[] args) => Console.WriteLine(m, args);
    public void Error(string m, Exception ex) => Console.WriteLine(ex);
    public void Error(string m) => Console.WriteLine(m);
}
'@ | Set-Content Program.cs
$mode = if ($Uploads) { "uploads" } else { "partial" }
dotnet run -c Release --disable-build-servers -- $Clients $mode | Select-String 'verified |phase |shutdown |error |Exception'
if ($LASTEXITCODE) { throw 'Benchmark failed' }
} finally {
    Pop-Location
    if ($workspace -and $workspace.FullName -eq $p -and $workspace.Parent.FullName -eq (Get-Item $env:TEMP).FullName -and $workspace.Name -match '^fs-test-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
