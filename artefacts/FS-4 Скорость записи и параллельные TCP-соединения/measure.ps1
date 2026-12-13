param([switch]$NoBuild, [ValidateRange(1,64)][int]$Clients = 8, [ValidateRange(1,64)][int]$MiB = 4, [ValidateRange(1,20)][int]$Rounds = 5)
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
int clients = int.Parse(args[0]), size = int.Parse(args[1]) * 1048576, rounds = int.Parse(args[2]);
var endpoint = new Service.Registry.Common.Entities.TcpClientResponseSettings
    { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
var data = new byte[size];
new Random(7).NextBytes(data);
foreach (var count in new[] { 1, clients }.Distinct())
{
    var peers = Enumerable.Range(0, count).Select(i =>
        new FileStorage.Contracts.Rest.Impl.FileStorage.TcpFileStorageService(endpoint)).ToArray();
    try
    {
        var times = new List<double>();
        var allocated = new List<long>();
        for (int round = 0; round <= rounds; round++)
        {
            using var ready = new CountdownEvent(count);
            using var gate = new ManualResetEventSlim();
            var ids = peers.Select(_ => Guid.NewGuid().ToString("N") + "12345678").ToArray();
            var jobs = peers.Select((client, i) => Task.Factory.StartNew(() =>
            {
                using var input = new MemoryStream(data, false);
                ready.Signal();
                gate.Wait();
                client.SaveBytes(ids[i], null, input, "bench");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            ready.Wait();
            long start = GC.GetTotalAllocatedBytes(true);
            var watch = Stopwatch.StartNew();
            gate.Set();
            Task.WaitAll(jobs);
            watch.Stop();
            long bytes = GC.GetTotalAllocatedBytes(true) - start;
            foreach (var id in ids)
            {
                var path = service.GetFullName(id, null);
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) throw new Exception("Content differs");
                File.Delete(path);
            }
            if (round == 0) continue;
            Console.WriteLine($"clients {count} round {round} ms {watch.Elapsed.TotalMilliseconds:F1} allocated {bytes}");
            times.Add(watch.Elapsed.TotalSeconds);
            allocated.Add(bytes);
        }
        times.Sort();
        allocated.Sort();
        int lo = (rounds - 1) / 2, hi = rounds / 2;
        double seconds = (times[lo] + times[hi]) / 2;
        Console.WriteLine($"clients {count} median MiB/s {count * size / 1048576.0 / seconds:F2} allocated {(allocated[lo] + allocated[hi]) / 2}");
    }
    finally { foreach (var peer in peers) peer.Dispose(); }
}
server.Stop();
if (!running.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Server shutdown");
if (Directory.EnumerateFiles("data", "*.tmp", SearchOption.AllDirectories).Any()) throw new Exception("Temporary files remain");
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
dotnet run -c Release --disable-build-servers -- $Clients $MiB $Rounds | Select-String 'clients |error |Exception|SaveToFile|MoveFile'
if ($LASTEXITCODE) { throw 'Benchmark failed' }
} finally {
    Pop-Location
    if ($workspace -and $workspace.FullName -eq $p -and $workspace.Parent.FullName -eq (Get-Item $env:TEMP).FullName -and $workspace.Name -match '^fs-test-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
