param([switch]$NoBuild, [switch]$Baseline, [ValidateRange(1,512)][int]$Clients = 512, [ValidateRange(5,86400)][int]$Seconds = 600, [string]$Csv = 'final.csv')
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
$source = if ($Baseline) { 'FileStorage.Tests/bin/FS11-baseline' } else { 'FileStorage.Tests/bin/Release/net6.0' }
Copy-Item "$source/*.dll" -Destination $p
Write-Output "Core $((Get-Item "$p/FileStorage.Core.dll").VersionInfo.FileVersion), TCP $((Get-Item "$p/FileStorage.Contracts.Impl.dll").VersionInfo.FileVersion)"
Set-Location $p
'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net6.0</TargetFramework><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><Reference Include="FileStorage.Core"/><Reference Include="Service.Registry"/><Reference Include="FileStorage.Contracts.Impl"/><Reference Include="Newtonsoft.Json"/><Reference Include="FileStorage.Contracts.Rest.Impl"/></ItemGroup></Project>' | Set-Content bench.csproj
@'
using Client = FileStorage.Contracts.Rest.Impl.FileStorage;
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
int clients = int.Parse(args[0]), duration = int.Parse(args[1]);
var endpoint = new Service.Registry.Common.Entities.TcpClientResponseSettings
    { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
var slots = (SemaphoreSlim)typeof(FileStorageFactory).Assembly.GetType("FileStorage.Core.Helpers.TcpUploads")
    .GetField("WriterSlots", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
var owners = (System.Collections.IDictionary)typeof(FileStorageFactory).Assembly.GetType("FileStorage.Core.Helpers.TcpUploads")
    .GetField("Owners", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
var commands = (HashSet<TcpClientContainer>)typeof(TcpClientRegistry).GetField("_commands",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(registry);
int Connections() { lock (commands) return commands.Count; }
var fileIds = Enumerable.Range(1,clients).Select(i => i.ToString("X40")).ToArray();
var buffers = fileIds.Select((_,i) => {
    var bytes = new byte[65536];
    new Random(i).NextBytes(bytes);
    return bytes;
}).ToArray();
var outputs = buffers.Select(data => new MemoryStream(data.Length)).ToArray();
var peers = new Client.TcpFileStorageService[clients];
int warmClients = Math.Min(16, clients - 1);
long IdleHeap(int count)
{
    if (!SpinWait.SpinUntil(() => Connections() == count, 5000)) throw new TimeoutException();
    Thread.Sleep(150);
    return GC.GetTotalMemory(true);
}
for (int i = 0; i < warmClients; i++) peers[i] = new Client.TcpFileStorageService(endpoint);
long initialHeap = IdleHeap(warmClients);
for (int i = warmClients; i < clients; i++) peers[i] = new Client.TcpFileStorageService(endpoint);
long idleBytes = (IdleHeap(clients) - initialHeap) / (clients - warmClients);
Console.WriteLine($"Idle bytes per pair: {idleBytes}");
using var process = Process.GetCurrentProcess();
int round = 0, aborted = 0, reconnects = 0, validated = 0;
var timer = Stopwatch.StartNew();
void Sample(string phase, int expected)
{
    if (!SpinWait.SpinUntil(() => Connections() == expected && owners.Count == 0 && slots.CurrentCount == 16, 5000))
        throw new Exception($"Not drained: connections {Connections()}, owners {owners.Count}, slots {slots.CurrentCount}");
    int locked = 0, probes = 0;
    foreach (var id in fileIds)
    {
        string path = service.GetFullName(id, null);
        if (!File.Exists(path)) continue;
        probes++;
        try { using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException) { locked++; }
    }
    int tmp = Directory.GetFiles("data", "*.tmp", SearchOption.AllDirectories).Length;
    var heap = GC.GetTotalMemory(true);
    process.Refresh();
    Console.WriteLine(FormattableString.Invariant($"sample,{phase},{timer.Elapsed.TotalSeconds:F2},{round},{validated},{aborted},{reconnects},{Connections()},{heap},{process.PrivateMemorySize64},{process.WorkingSet64},{process.Threads.Count},{ThreadPool.ThreadCount},{process.HandleCount},{16-slots.CurrentCount},{owners.Count},{probes},{locked},{tmp},{GC.CollectionCount(2)},{GC.GetTotalAllocatedBytes(true)},{idleBytes}"));
    if (tmp != 0 || locked != 0 || probes != clients) throw new Exception("Stale temporary file or busy file");
}
// Synchronous public clients must not starve the server thread pool.
using var phase = new Barrier(clients + 1);
using var shutdown = new CancellationTokenSource();
var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
var workers = Enumerable.Range(0, clients).Select(i => Task.Factory.StartNew(() => {
    while (true)
    {
        phase.SignalAndWait();
        if (shutdown.IsCancellationRequested) return;
        try
        {
            var data = buffers[i];
            BitConverter.TryWriteBytes(data.AsSpan(), round);
            using var source = new MemoryStream(data, false);
            var sink = outputs[i];
            sink.SetLength(0);
            peers[i].SaveBytes(fileIds[i], null, source, "live");
            peers[i].WriteToStream(fileIds[i], null, sink);
            if (!data.AsSpan().SequenceEqual(sink.GetBuffer().AsSpan(0, (int)sink.Length)))
                throw new InvalidDataException("Content mismatch");
            Interlocked.Increment(ref validated);
        }
        catch (Exception ex) { failures.Enqueue(ex); }
        phase.SignalAndWait();
    }
}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
void RunRound()
{
    round++;
    phase.SignalAndWait();
    phase.SignalAndWait();
    if (!failures.IsEmpty) throw new AggregateException(failures);
    if (validated != round * clients) throw new Exception("Missed client");
    if (round % 3 == 0)
    {
        int i = round / 3 % clients;
        peers[i].Dispose();
        peers[i] = new Client.TcpFileStorageService(endpoint);
        reconnects++;
    }
    using var interrupted = new Client.CommandTcpSocketClient(endpoint.Port.Value);
    interrupted.Connect(endpoint.Address);
    var result = interrupted.SendReceive(new Client.TcpCommonMessage {
        RequestId = "abort", Type = Client.TcpMessageType.Write,
        WriteCommand = new Client.WriteMessage {
            FileId = new string('b', 40), SessionId = round.ToString(), Content = new byte[65536], IsClose = false
        }
    });
    if (result.Error != null || slots.CurrentCount >= 16) throw new Exception("Missing active writer");
    aborted++;
}
try
{
    for (int i = 0; i < 5; i++) RunRound();
    timer.Restart();
    Sample("warm", clients);
    int next = 10;
    while (timer.Elapsed.TotalSeconds < duration)
    {
        RunRound();
        if (timer.Elapsed.TotalSeconds >= next)
        {
            Sample("active", clients);
            next += 10;
        }
    }
    Sample("drained", clients);
}
finally
{
    shutdown.Cancel();
    phase.SignalAndWait();
    Task.WaitAll(workers);
    foreach (var client in peers) client.Dispose();
    foreach (var sink in outputs) sink.Dispose();
    server.Stop();
    if (!running.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Server shutdown");
}
Sample("stopped", 0);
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
$out = Join-Path $PSScriptRoot $Csv
'kind,phase,seconds,rounds,verified,aborted,reconnects,connections,heap,private,working_set,os_threads,pool_threads,process_handles,open_writers,owners,files_probed,locked,tmp,gen2,allocated,idle_bytes' | Set-Content $out
dotnet run -c Release --disable-build-servers -- $Clients $Seconds | ForEach-Object {
    if ($_ -like 'sample,*') { Add-Content $out $_; Write-Output $_ }
    elseif ($_ -notmatch 'warning |предупреждение ') { Write-Output $_ }
}
if ($LASTEXITCODE) { throw 'Soak failed' }
} finally {
    Pop-Location
    if ($workspace -and $workspace.FullName -eq $p -and $workspace.Parent.FullName -eq (Get-Item $env:TEMP).FullName -and $workspace.Name -match '^fs-test-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
