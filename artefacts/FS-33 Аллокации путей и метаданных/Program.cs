using FileStorage.Core;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using Storage = FileStorage.Core.FileStorage;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
try
{
    var settings = new FileStorageSettings(root);
    var index = new FileStorageVirtual();
    using var files = new Storage("files", settings, index, null);
    using var folders = new FolderStorage("folders", settings, index, null);
    Console.WriteLine("store,operation,n,bytes_op,ns_op,gen0,gen1,gen2");
    foreach (var kind in new[] { "files", "folders", "short" })
    {
        bool plain = kind == "files";
        var entries = Enumerable.Range(1, 64).Select(i => new FolderStorageInfo
        {
            FolderId = kind == "short" ? "a" : new string('b', 34) + i.ToString("x6"),
            FileId = new string('a', 34) + i.ToString("x6")
        }).ToArray();
        string Name(FolderStorageInfo e, bool create = false) => plain ? files.GetFullFileName(e.FileId, create) : folders.GetFullFileName(e, create);
        bool Exists(FolderStorageInfo e) => plain ? files.Exists(e.FileId) : folders.Exists(e);
        long Size(FolderStorageInfo e) => plain ? files.GetSize(e.FileId) : folders.GetSize(e);
        foreach (var e in entries) File.WriteAllBytes(Name(e, true), new byte[123]);
        var archive = new FolderStorageInfo { FolderId = entries[0].FolderId, FileId = new string('c', 40) };
        var missing = new FolderStorageInfo { FolderId = entries[0].FolderId, FileId = new string('d', 40) };
        using (var zip = ZipFile.Open(Name(archive,true)+".zip", ZipArchiveMode.Create))
        using (var output = zip.CreateEntry(archive.FileId).Open()) output.Write(new byte[4096]);
        index.Drop();
        if (plain) files.GetCount(); else folders.GetCount();
        int n = kind == "short" ? 3000 : 50000;
        Run("name", n, i => Name(entries[i & 63]).Length, Name(entries[0]).Length);
        Run("exists", n, i => Exists(entries[i & 63]) ? 1 : 0, 1);
        Run("size", 5000, i => Size(entries[i & 63]), 123);
        Run("absent", 1500, i => Exists(missing) ? 1 : 0, 0);
        Run("zip_exists", 2000, i => Exists(archive) ? 1 : 0, 1);
        Run("zip_size", 500, i => Size(archive), 4096);

        void Run(string op, int count, Func<int,long> invoke, long expected)
        {
            for (int i=0; i<500; i++) if (invoke(i) != expected) throw new InvalidDataException(op);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int a=GC.CollectionCount(0), b=GC.CollectionCount(1), c=GC.CollectionCount(2);
            long start = Stopwatch.GetTimestamp(), checksum = 0;
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i=0; i<count; i++) checksum += invoke(i);
            bytes = GC.GetAllocatedBytesForCurrentThread()-bytes;
            long end = Stopwatch.GetTimestamp();
            if (checksum != expected * count) throw new InvalidDataException(op);
            Console.WriteLine($"{kind},{op},{count},{(double)bytes/count:F2},{(end-start)*1e9/Stopwatch.Frequency/count:F1},{GC.CollectionCount(0)-a},{GC.CollectionCount(1)-b},{GC.CollectionCount(2)-c}");
        }
    }
}
finally {if (Directory.Exists(root)) Directory.Delete(root, true);}
