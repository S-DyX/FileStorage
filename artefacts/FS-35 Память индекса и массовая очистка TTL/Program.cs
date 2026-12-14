using FileStorage.Core;
using FileStorage.Core.Interfaces;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Storage = FileStorage.Core.FileStorage;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int files = int.Parse(args[0]), rows = int.Parse(args[1]);
string root = Path.Combine(AppContext.BaseDirectory, "fs35-" + Guid.NewGuid().ToString("N"));
var settings = new FileStorageSettings(root);
var cutoff = DateTime.UtcNow.AddDays(-7);
Console.WriteLine("scenario,count,ms,allocated_mib,peak_managed_delta_mib,read_ops,write_ops,write_bytes,other_ops,retained_mib");
try
{
    string Id(int i) => (i % 64).ToString("x6") + i.ToString("x34");
    var journal = Directory.CreateDirectory(Path.Combine(root,"large","Log","202401")).FullName;
    var now = DateTime.UtcNow;
    var old = cutoff.AddDays(-40);
    using (var output = new StreamWriter(Path.Combine(journal,"202401.log"),false,Encoding.UTF8,65536))
        for (int i=0;i<rows;i++) output.WriteLine($"{(i%4==0 ? now : old).AddTicks(i):O};{Id(i)};;1;1");
    if (files == 0)
    {
        for(int run=0;run<5;run++)
        {
            using var index = new Storage("large",settings,new FileStorageVirtual(),null);
            Measure("cold" + run,rows,()=> {
                if (index.GetLogDateById(Id(rows-1)) == null) throw new InvalidDataException();
            });
            GC.KeepAlive(index);
        }
        return;
    }
    using (var store = new Storage("large",settings,new FileStorageVirtual(),null))
    {
        for(int i=0;i<files;i++) File.WriteAllBytes(store.GetFullFileName(Id(i),true), new byte[]{1});
        Measure("cold",rows,()=> {
            if (store.GetLogDateById(Id(rows-1)) == null) throw new InvalidDataException();
        });
        Measure("ttl",rows,()=> store.ClearTtl(cutoff));
        for(int i=0;i<files;i++)
            if(File.Exists(store.GetFullFileName(Id(i))) != (i%4==0)) throw new InvalidDataException();
    }
    using var reopened = new Storage("large",settings,new FileStorageVirtual(),null);
    if (reopened.GetLogDateById(Id(0)) == null || reopened.GetLogDateById(Id(files+1)) != null ||
        reopened.GetLogDateById(Id(1)) <= cutoff || reopened.GetLogDateById(Id(1)) == null)
        throw new InvalidDataException();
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
    Console.WriteLine($"{name},{count},{watch.Elapsed.TotalMilliseconds:F2},{delta/1048576d:F2},{(peak-mem)/1048576d:F2},{after[0]-before[0]},{after[1]-before[1]},{after[4]-before[4]},{after[2]-before[2]},{retained/1048576d:F2}");
}
static ulong[] Io()
{
    var data=new ulong[6];
    if (!GetProcessIoCounters(new IntPtr(-1),data)) throw new IOException();
    return data;
}
[DllImport("kernel32.dll")]
static extern bool GetProcessIoCounters(IntPtr process,[Out] ulong[] data);
