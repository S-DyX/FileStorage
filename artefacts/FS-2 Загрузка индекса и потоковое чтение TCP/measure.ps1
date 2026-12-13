param([switch]$NoBuild)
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
'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net6.0</TargetFramework><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><Reference Include="FileStorage.Core"/><Reference Include="FileStorage.Contracts.Impl"/><Reference Include="Newtonsoft.Json"/><Reference Include="FileStorage.Contracts.Rest.Impl"/></ItemGroup></Project>' | Set-Content bench.csproj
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
var logDir=Directory.CreateDirectory("data/Default/Log/202401");
using(var output=new StreamWriter(Path.Combine(logDir.FullName,"202401.log"))){
for(int i=0;i<250000;i++) output.WriteLine($"2024-01-02T03:04:05.0000000Z;{i:X40};;1;123");
output.WriteLine($"2022-01-02T03:04:05.0000000Z;expired;;3;123");}
var settings=new FileStorageSettings(Path.GetFullPath("data"));
var logger=new Logger();
using var factory=new FileStorageFactory(settings,new FileStorageVirtual(),logger);
var fs=factory.Get(null);
Measure("load",()=>{if(fs.GetLogDateById(123.ToString("X40"))==null)throw new Exception();});
Measure("TTL",()=>fs.ClearTtl(new DateTime(2023,1,1,0,0,0,DateTimeKind.Utc)));
Console.WriteLine("lines "+Directory.GetFiles("data","*.log",SearchOption.AllDirectories).Sum(f=>File.ReadLines(f).Count()));
var service=new FileStorageService(factory,null,settings,logger);
var id=new string('a',40);
var data=new byte[16*1024*1024];new Random(7).NextBytes(data);
using(var input=new MemoryStream(data))service.SaveStream(input,id,null);
using var registry=new TcpClientRegistry(logger);
var processor=new MessageProcessingService(registry,null,null,logger,factory,service);
var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
using var peer=new FileStorage.Contracts.Rest.Impl.FileStorage.CommandTcpSocketClient(((IPEndPoint)listener.LocalEndpoint).Port);
typeof(FileStorage.Contracts.Rest.Impl.FileStorage.CommandTcpSocketClient).GetField("_ip",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).SetValue(peer,"127.0.0.1");
peer.Connect(true);
var server=listener.AcceptTcpClient();listener.Stop();
registry.AddCommand(server,server.GetStream(),"",processor);
void Read(int len) {
    var msg=new TcpCommonMessage {Type=TcpMessageType.Read, RequestId="x", ReadCommand=new ReadMessage{FileId=id,Length=len}};
    peer.Send(JsonConvert.SerializeObject(msg));
    var result=peer.GetMessage("x").ReadCommand.Content;
    if(!data.AsSpan(0,len==0?data.Length:len).SequenceEqual(result)) throw new Exception("Content differs");
}
Read(100);
Measure("TCP 1MiB",()=>Read(1024*1024));
Measure("TCP 16MiB",()=>Read(0));
sealed class Logger:ILocalLogger{
public bool IsDebugEnabled=>false;public bool IsInfoEnabled=>false;public bool IsWarnEnabled=>false;
public void Info(object m){} public void Debug(object m){}public void ErrorFormat(string m,params object[] args){}public void Error(string m,Exception ex)=>Console.WriteLine(ex);public void Error(string m)=>Console.WriteLine(m);}
'@ | Set-Content Program.cs
dotnet run -c Release | Select-String 'elapsed |lines |error |Exception'
if ($LASTEXITCODE) { throw 'Benchmark failed' }
} finally {
    Pop-Location
    if ($workspace -and $workspace.FullName -eq $p -and $workspace.Parent.FullName -eq (Get-Item $env:TEMP).FullName -and $workspace.Name -match '^fs-test-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
