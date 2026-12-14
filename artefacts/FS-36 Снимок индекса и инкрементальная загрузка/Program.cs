using FileStorage.Core;
using FileStorage.Core.Interfaces;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using FileStorage.Core.Entities;
using Storage = FileStorage.Core.FileStorage;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
static string Id(int i) => (i % 64).ToString("x6") + i.ToString("x34");
if (args[0] == "verify")
{
    int count = int.Parse(args[2]);
    var stamp = new DateTime(long.Parse(args[3]), DateTimeKind.Utc);
    using var reopened = new Storage("large",new FileStorageSettings(args[1]),new FileStorageVirtual(),null);
    Measure("process",count,()=> {
        for(int i=0;i<count;i+=997)
            if (reopened.GetLogDateById(Id(i)) != stamp.AddTicks(i)) throw new InvalidDataException();
    });
    return;
}
int tail = int.Parse(args[0]), rows = int.Parse(args[1]);
string root = Path.Combine(AppContext.BaseDirectory, "fs36-" + Guid.NewGuid().ToString("N"));
var settings = new FileStorageSettings(root);

Console.WriteLine("scenario,count,ms,allocated_mib,peak_managed_delta_mib,read_ops,write_ops,write_bytes,other_ops,retained_mib,read_bytes");
try
{

    var month = DateTime.UtcNow.ToString("yyyyMM");
    var journal = Directory.CreateDirectory(Path.Combine(root,"large","Log",month)).FullName;
    var file = Path.Combine(journal,month + ".log");
    var snapshot = Path.Combine(root,"large","Log","index.snapshot");
    var now = DateTime.UtcNow.AddMinutes(-1);
    using (var output = new StreamWriter(file,false,Encoding.UTF8,65536))
        for (int i=0;i<rows;i++) output.WriteLine($"{now.AddTicks(i):O};{Id(i)};;1;1");
    void Load(string name,int count,bool checkpoint=false)
    {
        var store = new Storage("large",settings,new FileStorageVirtual(),null);
        try {
            Measure(name,count,()=> {
                if (store.GetLogDateById(Id(count-1)) != now.AddTicks(count-1) ||
                    store.GetLogDateById(Id(0)) != now) throw new InvalidDataException();
            });
        }
        finally {
            if (checkpoint) Measure("checkpoint",count,store.Dispose);
            else store.Dispose();
        }
    }
    Load("initial",rows,true);
    if(args[2]=="new" && !File.Exists(snapshot)) throw new InvalidDataException("missing snapshot");
    for(int i=0;i<5;i++) Load("restart"+i,rows);
    var start = new ProcessStartInfo("dotnet") { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true };
    foreach(string arg in new[]{ Assembly.GetExecutingAssembly().Location,"verify",root,rows.ToString(),now.Ticks.ToString() })
        start.ArgumentList.Add(arg);
    using(var child = Process.Start(start))
    {
        Console.Write(child.StandardOutput.ReadToEnd());
        child.WaitForExit();
        if(child.ExitCode!=0) throw new InvalidDataException("Process restart failed");
    }
    using (var append = new FileStorageLog(Path.Combine(root,"large")))
        for(int i=rows;i<rows+tail;i++) append.Write(new EventMessage{
            Id=Id(i),Time=now.AddTicks(i),Type=EventType.FileSave,Size=1});
    Load("own_tail",rows+tail);
    rows += tail;
    using (var output = new StreamWriter(file,true,Encoding.UTF8,65536))
        for (int i=rows;i<rows+tail;i++) output.WriteLine($"{now.AddTicks(i):O};{Id(i)};;1;1");
    Load("tail",rows+tail);
    if(args[2]=="new")
    {
        using (var stream = File.Open(snapshot,FileMode.Open,FileAccess.ReadWrite))
        {
            stream.Position=stream.Length/2;
            int value=stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(value^1));
        }
        Load("corrupt",rows+tail);
        Load("repaired",rows+tail);
    }
}
finally {if (Directory.Exists(root)) Directory.Delete(root,true);}

static void Measure(string name,int count,Action run)
{
    using var stop = new ManualResetEventSlim();
    long peak=0;
    var sampler = new Thread(()=> {
        do {peak=Math.Max(peak, GC.GetTotalMemory(false));} while (!stop.Wait(5));
    }) {IsBackground=true};
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    long mem=GC.GetTotalMemory(false);
    sampler.Start();
    var before=Io();
    long alloc=GC.GetTotalAllocatedBytes(true);
    var watch=Stopwatch.StartNew();
    try { run(); }
    finally {watch.Stop(); stop.Set(); sampler.Join();}
    long delta=GC.GetTotalAllocatedBytes(true)-alloc;
    var after=Io();
    peak=Math.Max(peak,GC.GetTotalMemory(false));
    var retained=GC.GetTotalMemory(true)-mem;
    Console.WriteLine($"{name},{count},{watch.Elapsed.TotalMilliseconds:F2},{delta/1048576d:F2},{(peak-mem)/1048576d:F2},{after[0]-before[0]},{after[1]-before[1]},{after[4]-before[4]},{after[2]-before[2]},{retained/1048576d:F2},{after[3]-before[3]}");
}
static ulong[] Io()
{
    var data=new ulong[6];
    if (!GetProcessIoCounters(new IntPtr(-1),data)) throw new IOException();
    return data;
}
[DllImport("kernel32.dll")]
static extern bool GetProcessIoCounters(IntPtr process,[Out] ulong[] data);
