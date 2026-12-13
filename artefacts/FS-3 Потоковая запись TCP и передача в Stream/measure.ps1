param([switch]$NoBuild, [switch]$Large)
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
using System.Text;
using FileStorage.Core;
using FileStorage.Core.Interfaces;
using FileStorage.Contracts.Impl;
using FileStorage.Contracts.Impl.Connections;
using Newtonsoft.Json;
void Measure(string name, Action work){
var sw=new Stopwatch();
var start=GC.GetTotalMemory(true);
long peak=start;
bool done=false;
var t=new Thread(()=>{while(!Volatile.Read(ref done)){peak=Math.Max(peak,GC.GetTotalMemory(false));Thread.Sleep(1);}}){IsBackground=true};
t.Start();long alloc=GC.GetTotalAllocatedBytes(true);sw.Start();work();sw.Stop();
Volatile.Write(ref done,true); t.Join();
Console.WriteLine($"{name} elapsed {sw.ElapsedMilliseconds}ms allocated {GC.GetTotalAllocatedBytes(true)-alloc} heap change {peak-start} retained {GC.GetTotalMemory(true)-start}");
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
using var client = new FileStorage.Contracts.Rest.Impl.FileStorage.TcpFileStorageService(new Service.Registry.Common.Entities.TcpClientResponseSettings
    { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
void Transfer(int size, bool warmup)
{
    var data = new byte[size];
    new Random(7).NextBytes(data);
    using var input = new MemoryStream(data);
    using var output = new MemoryStream(size);
    var id = Guid.NewGuid().ToString("N") + "12345678";
    void Write() => client.SaveBytes(id, null, input, "bench");
    void Read() => client.WriteToStream(id, null, output);
    if (warmup) { Write(); Read(); }
    else { Measure($"write {size}", Write); Measure($"read {size}", Read); }
    if (!data.AsSpan().SequenceEqual(output.GetBuffer().AsSpan(0, (int)output.Length))) throw new Exception("Content differs");
}
Transfer(65537, true);
Transfer(1048576, false);
Transfer(4194304, false);
if (args.Contains("large")) Transfer(16777216, false);
sealed class Logger:ILocalLogger{
public bool IsDebugEnabled=>false;public bool IsInfoEnabled=>false;public bool IsWarnEnabled=>false;
public void Info(object m){} public void Debug(object m){}public void ErrorFormat(string m,params object[] args){}public void Error(string m,Exception ex)=>Console.WriteLine(ex);public void Error(string m)=>Console.WriteLine(m);}
'@ | Set-Content Program.cs
$mode = if ($Large) { "large" } else { "normal" }
dotnet run -c Release --disable-build-servers -- $mode | Select-String 'elapsed |lines |error |Exception|SaveToFile|MoveFile|FileStream..ctor'
if ($LASTEXITCODE) { throw 'Benchmark failed' }
} finally {
    Pop-Location
    if ($workspace -and $workspace.FullName -eq $p -and $workspace.Parent.FullName -eq (Get-Item $env:TEMP).FullName -and $workspace.Name -match '^fs-test-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
