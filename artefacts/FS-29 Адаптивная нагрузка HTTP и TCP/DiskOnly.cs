using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

static class DiskOnly
{
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security,
        int creation, int flags, IntPtr template);

    internal static async Task Run(bool through)
    {
        const int mb = 1 << 20;
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var buffers = Enumerable.Range(0,8).Select(i =>
            {
                var bytes = GC.AllocateArray<byte>(mb+4095,true);
                new Random(i).NextBytes(bytes);
                int start = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(bytes,0).ToInt64() & 4095);
                return bytes.AsMemory(start,mb);
            }).ToArray();
            Console.WriteLine("mode,mib,elapsed_ms,write_us,flush_us");
            foreach (var mode in through ? new[]{"merged","wt","direct-wt","direct-wt","wt","merged","wt","merged","direct-wt","merged","direct-wt","wt"} : new[]{"default","direct","merged","merged","direct","default","direct","merged","default","default","merged","direct"})
            {
                long write = 0, flush = 0;
                var clock = Stopwatch.StartNew();
                await Task.WhenAll(Enumerable.Range(0,8).Select(async i =>
                {
                    await Task.Yield();
                    for(int n=0;n<64;n++)
                    {
                        var path = Path.Combine(root,i+".part");
                        using var handle = CreateFileW(path,0x40000000,1,IntPtr.Zero,2,
                            0x40000000 | (mode.StartsWith("direct")?0x20000000:0x08000000) | (mode.EndsWith("wt") ? (int)FileOptions.WriteThrough : 0),IntPtr.Zero);
                        if(handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                        using var file = new FileStream(handle,FileAccess.Write,1,true);
                        var start = Stopwatch.GetTimestamp();
                        if(mode=="default")
                        {
                            for(int p=0;p<mb;p+=65536) await file.WriteAsync(buffers[i].Slice(p,65536));
                        }
                        else await file.WriteAsync(buffers[i]);
                        var end = Stopwatch.GetTimestamp();
                        if (!mode.EndsWith("wt")) file.Flush(true);
                        Interlocked.Add(ref flush,Stopwatch.GetTimestamp()-end);
                        Interlocked.Add(ref write,end-start);
                    }
                }));
                Console.WriteLine(FormattableString.Invariant($"{mode},512,{clock.ElapsedMilliseconds},{write*1e6/512/Stopwatch.Frequency:F2},{flush*1e6/512/Stopwatch.Frequency:F2}"));
            }
            for(int i=0;i<8;i++) if(!File.ReadAllBytes(Path.Combine(root,i+".part")).AsSpan().SequenceEqual(buffers[i].Span)) throw new InvalidDataException();
        }
        finally { Directory.Delete(root,true); }
    }
}
