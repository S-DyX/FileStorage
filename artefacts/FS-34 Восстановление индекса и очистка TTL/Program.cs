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
string root = Path.Combine(AppContext.BaseDirectory, "fs34-" + Guid.NewGuid().ToString("N"));
var settings = new FileStorageSettings(root);
var cutoff = DateTime.UtcNow.AddDays(-7);
Console.WriteLine("scenario,count,ms,allocated_mib,peak_managed_delta_mib,read_ops,write_ops,write_bytes,other_ops");
try
{
    foreach (bool folder in new[] { false, true })
    {
        var index = new FileStorageVirtual();
        using var store = new Storage("files", settings, index, null);
        using var dirs = new FolderStorage("folders", settings, index, null);
        object instance = folder ? dirs : store;
        var log = (FileStorageLog)instance.GetType().GetField("_log", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(instance);
        var label = folder ? "folder" : "file";
        string PathFor(int i)
        {
            string prefix = (i % 128).ToString("x6");
            string id = prefix + i.ToString("x34");
            return folder ? dirs.GetFullFileName(new FolderStorageInfo {FolderId=prefix+"xyz", FileId=id},true)
                          : store.GetFullFileName(id,true);
        }
        for (int i=0;i<files;i++) File.WriteAllBytes(PathFor(i), new byte[]{1});
        void Refresh() { if (folder) dirs.RefreshLog(); else store.RefreshLog(); log.Flush(); }
        void Count() { if ((folder ? dirs.GetCount() : store.GetCount()) != files) throw new InvalidDataException(); }
        Measure(label+"_restore",files,Refresh);
        Measure(label+"_count",files,Count);
        Measure(label+"_repeat",files,Refresh);
        Measure(label+"_ttl",files,()=> {if (folder) dirs.ClearTtl(cutoff); else store.ClearTtl(cutoff);});
        Count();
        if (!File.Exists(PathFor(0))) throw new InvalidDataException();
    }

    var journal = Directory.CreateDirectory(Path.Combine(root,"large","Log","202401")).FullName;
    var now = DateTime.UtcNow.ToString("O");
    using (var output = new StreamWriter(Path.Combine(journal,"202401.log"),false,Encoding.UTF8,65536))
        for (int i=0;i<rows;i++) output.WriteLine($"{now};{i:x40};;1;1");
    using var large = new Storage("large",settings,new FileStorageVirtual(),null);
    Measure("journal_ttl",rows,()=>large.ClearTtl(cutoff));
    using var reopened = new Storage("large",settings,new FileStorageVirtual(),null);
    Measure("journal_reload",rows,()=> {
        if (reopened.GetLogDateById((rows-1).ToString("x40")) == null) throw new InvalidDataException();
    });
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
    Console.WriteLine($"{name},{count},{watch.Elapsed.TotalMilliseconds:F2},{delta/1048576d:F2},{(peak-mem)/1048576d:F2},{after[0]-before[0]},{after[1]-before[1]},{after[4]-before[4]},{after[2]-before[2]}");
}
static ulong[] Io()
{
    var data=new ulong[6];
    if (!GetProcessIoCounters(new IntPtr(-1),data)) throw new IOException();
    return data;
}
[DllImport("kernel32.dll")]
static extern bool GetProcessIoCounters(IntPtr process,[Out] ulong[] data);
