param([switch]$NoBuild, [ValidateRange(1,64)][int]$Clients = 1, [ValidateRange(1,64)][int]$MiB = 4, [ValidateRange(1,100)][int]$Rounds = 15, [switch]$Compare, [switch]$Interleave, [switch]$AgainstFS9, [switch]$CrossVersion, [switch]$Transfers, [switch]$CompareFiles, [ValidateSet('first','last','middle','same')][string]$Change = 'first', [ValidateRange(1,10)][int]$Pairs = 2, [string]$Csv = "speed.csv")
$ErrorActionPreference = 'Stop'
if ($Interleave) {
    $AgainstFS9 = $true
    if ($CompareFiles -or $CrossVersion) { throw 'Interleave requires the TCP transfer scenario' }
    $Compare = $true
    $Transfers = $true
}
if ($CompareFiles) { $Compare = $true; $Transfers = $true }
if ($CrossVersion) { $Compare = $true; $Transfers = $true }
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
$previous = if ($AgainstFS9) { 'FS9' } else { 'FS10' }
$baseline = if ($AgainstFS9) { 'FS10-baseline' } else { 'FS11-baseline' }
$base = Join-Path (Get-Location) "FileStorage.Tests/bin/$baseline"
if ($Compare -and !(Test-Path "$base/FileStorage.Core.dll")) { throw "Missing $baseline" }
$candidate = (Resolve-Path 'FileStorage.Tests/bin/Release/net6.0').Path
if ($Compare) { Copy-Item "$base/FileStorage*.dll" -Destination $p -Force }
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
if (bool.Parse(args[6]))
{
    // Замер сравнения отдельно от записи, передачи TCP и сжатия.
    var disk = typeof(FileStorageFactory).Assembly.GetType("FileStorage.Core.Helpers.AsyncDisk", true);
    var equal = disk.GetMethod("EqualAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
    var headerType = equal.GetParameters()[2].ParameterType;
    int iterations = int.Parse(args[2]);
    foreach (int length in new[] { 4194304, 16777216 })
    {
        var payload = new byte[length];
        new Random(11).NextBytes(payload);
        File.WriteAllBytes("target", payload);
        var header = Activator.CreateInstance(headerType, BitConverter.ToUInt64(payload), "", false);
        object[] parameters = { "target", "staged", header, CancellationToken.None };
        foreach (var (kind, offset) in new[] { ("last", length - 1), ("middle", length / 2), ("other", length / 3), ("same", -1) })
        {
            if (offset >= 0) payload[offset] ^= 1;
            File.WriteAllBytes("staged", payload);
            if (offset >= 0) payload[offset] ^= 1;
            for (int i = -2; i <= iterations; i++)
            {
                long before = GC.GetTotalAllocatedBytes(true);
                var sw = Stopwatch.StartNew();
                bool result = await (ValueTask<bool>)equal.Invoke(null, parameters);
                sw.Stop();
                long allocated = GC.GetTotalAllocatedBytes(true) - before;
                if (result != (offset == -1)) throw new Exception("Incorrect comparison");
                if (i > 0) Console.WriteLine(FormattableString.Invariant($"{args[3]},{kind},{length},{i},{sw.Elapsed.TotalMilliseconds:F4},{allocated}"));
            }
        }
    }
    return;
}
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
if (bool.Parse(args[4]))
{
    using var client = new FileStorage.Contracts.Rest.Impl.FileStorage.TcpFileStorageService(endpoint);
    bool interleave = args.Length > 7 && args[7] == "paired";
    foreach (var length in interleave ? new[] { 4194304, 16777216 } : new[] { 32768, 65536, 262143, 4194304, 16777216 })
    {
        var payload = new byte[length];
        new Random(length).NextBytes(payload);
        var id = Guid.NewGuid().ToString("N") + "12345678";
        using var output = new MemoryStream(length);
        for (int round = -2; round <= rounds; round++)
        {
            if (interleave && Console.ReadLine() == null) throw new EndOfStreamException();
            if (args[5] == "first") BitConverter.TryWriteBytes(payload.AsSpan(), round);
            if (args[5] == "middle") BitConverter.TryWriteBytes(payload.AsSpan(length / 2), round);
            if (args[5] == "last") BitConverter.TryWriteBytes(payload.AsSpan(length - sizeof(int)), round);
            using var input = new MemoryStream(payload, false);
            output.SetLength(0);
            long start = GC.GetTotalAllocatedBytes(true);
            var watch = Stopwatch.StartNew();
            client.SaveBytes(id, null, input, "bench");
            watch.Stop();
            long written = GC.GetTotalAllocatedBytes(true) - start;
            double ms = watch.Elapsed.TotalMilliseconds;
            start = GC.GetTotalAllocatedBytes(true);
            watch.Restart();
            client.WriteToStream(id, null, output);
            watch.Stop();
            long read = GC.GetTotalAllocatedBytes(true) - start;
            if (!output.GetBuffer().AsSpan(0, (int)output.Length).SequenceEqual(payload))
                throw new Exception("Content differs");
            if (round <= 0 && !interleave) continue;
            Console.WriteLine(FormattableString.Invariant($"{args[3]},write,{length},{round},{ms:F4},{written}"));
            Console.WriteLine(FormattableString.Invariant($"{args[3]},read,{length},{round},{watch.Elapsed.TotalMilliseconds:F4},{read}"));
        }
    }
}
else
{
    var data = new byte[size];
    new Random(7).NextBytes(data);
    foreach (var count in new[] { 1, clients }.Distinct())
    {
        var peers = Enumerable.Range(0, count).Select(i =>
            new FileStorage.Contracts.Rest.Impl.FileStorage.TcpFileStorageService(endpoint)).ToArray();
        try
        {
            var times = new List<double>();
            var label = args[3];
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
                Console.WriteLine(FormattableString.Invariant($"{label},{count},{size},{round},{watch.Elapsed.TotalMilliseconds:F4},{bytes}"));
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
dotnet build bench.csproj -c Release --disable-build-servers -v:q | Select-String 'error |ошибка '
if ($LASTEXITCODE) { throw 'Build failed' }
$out = Join-Path $PSScriptRoot $Csv
$column = if ($Transfers) { 'operation' } else { 'clients' }
"run,$column,bytes,round,ms,allocated" | Set-Content $out
if ($Interleave) {
    # Три отдельных процесса. В каждый момент выполняется только один цикл.
    $workers = @{}
    $labels = 'FS9', 'FS10', 'FS11'
    try {
        foreach ($label in $labels) {
            $work = Join-Path $p $label
            Copy-Item bin/Release/net6.0 -Destination $work -Recurse
            $source = switch ($label) {
                'FS9' { Join-Path $PSScriptRoot '../../FileStorage.Tests/bin/FS10-baseline' }
                'FS10' { Join-Path $PSScriptRoot '../../FileStorage.Tests/bin/FS11-baseline' }
                'FS11' { $candidate }
            }
            Copy-Item "$source/FileStorage*.dll" -Destination $work -Force
            $info = [Diagnostics.ProcessStartInfo]::new('dotnet', "bench.dll 1 4 $Rounds $label True $Change False paired")
            $info.WorkingDirectory = $work
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.RedirectStandardInput = $true
            $info.RedirectStandardOutput = $true
            $workers[$label] = [Diagnostics.Process]::Start($info)
            Write-Output "$label $((Get-Item "$work/FileStorage.Contracts.Impl.dll").VersionInfo.FileVersion)"
        }
        foreach ($length in 4194304,16777216) {
            for ($i=-2; $i -le $Rounds; $i++) {
                # Ротация позиции каждой версии в тройке.
                for ($j=0; $j -lt 3; $j++) {
                    $label = $labels[($i+2+$j)%3]
                    $worker = $workers[$label]
                    $worker.StandardInput.WriteLine('go')
                    foreach ($op in 'write','read') {
                        $line = $worker.StandardOutput.ReadLine()
                        if ($line -notlike "$label,$op,$length,$i,*") { throw "Unexpected result for $label ($line)" }
                        if ($i -gt 0) { Add-Content $out $line }
                    }
                }
            }
        }
        foreach ($worker in $workers.Values) {
            if (!$worker.WaitForExit(15000) -or $worker.ExitCode) { throw 'Benchmark failed' }
        }
    } finally {
        foreach ($worker in $workers.Values) {
            try { $worker.StandardInput.Close() } catch [IO.IOException] { }
            if (!$worker.WaitForExit(15000)) { $worker.Kill(); $worker.WaitForExit() }
            $worker.Dispose()
        }
    }
    return
}
$sets = if ($Compare) {
    for ($i=1; $i -le $Pairs; $i++) {
        if ($i % 2) { "$previous-$i"; "FS11-$i" } else { "FS11-$i"; "$previous-$i" }
    }
} else { 'FS11-1' }
foreach ($label in $sets) {
    $source = if ($label -like "$previous-*") { $base } else { $candidate }
    Copy-Item "$source/FileStorage*.dll" -Destination bin/Release/net6.0 -Force
    if ($CrossVersion) {
        $client = if ($label -like "$previous-*") { $candidate } else { $base }
        Copy-Item "$client/FileStorage.Contracts.Rest.Impl.dll" -Destination bin/Release/net6.0 -Force
        $label += if ($client -eq $candidate) { "-client11" } else { "-client" + $previous.Substring(2) }
    }
    Write-Output "$label $((Get-Item bin/Release/net6.0/FileStorage.Contracts.Impl.dll).VersionInfo.FileVersion)"
    dotnet bin/Release/net6.0/bench.dll $Clients $MiB $Rounds $label $Transfers.IsPresent $Change $CompareFiles.IsPresent | ForEach-Object {
        if ($_ -like 'FS*,*') { Add-Content $out $_ } else { Write-Output $_ }
    }
    if ($LASTEXITCODE) { throw 'Benchmark failed' }
}
} finally {
    Pop-Location
    if ($workspace -and $workspace.FullName -eq $p -and $workspace.Parent.FullName -eq (Get-Item $env:TEMP).FullName -and $workspace.Name -match '^fs-test-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
