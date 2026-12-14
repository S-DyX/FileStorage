using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

static class RenameProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security, int mode, int flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileExW(string source, string destination, int flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] info, int size);

    public static async Task Run(int iterations)
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Console.WriteLine("round,mode,workers,count,elapsed_ms,kernel_ms,cpu_ms,rename_us,retries");
            using var p = Process.GetCurrentProcess();
            foreach (int workers in new[] { 1, 8 })
            for (int round = 0; round < 4; round++)
            foreach (var mode in round % 2 == 0 ? new[] { "managed","native","handle" } : new[] { "handle","native","managed" })
            {
                long ticks = 0;
                int retries = 0;
                async ValueTask Rename(Action action)
                {
                    for (int i = 0; ; i++)
                    {
                        try { action(); return; }
                        catch (Exception ex) when (i < 5 && (ex is Win32Exception w ? w.NativeErrorCode : ex.HResult & 65535) is 5 or 32 or 33)
                        {
                            Interlocked.Increment(ref retries);
                            await Task.Delay(2 << i);
                        }
                    }
                }
                async Task Work(int id)
                {
                    var bytes = new byte[65536];
                    new Random(id).NextBytes(bytes);
                    string target = Path.Combine(root, id.ToString("x40")), temp = target + "_.tmp";
                    int offset = 2 * IntPtr.Size;
                    var info = new byte[offset + 8 + target.Length * 2];
                    info[0] = 1;
                    BitConverter.TryWriteBytes(info.AsSpan(offset), target.Length * 2);
                    Encoding.Unicode.GetBytes(target, info.AsSpan(offset + 4));
                    for (int i = 0; i < iterations; i++)
                    {
                        BitConverter.TryWriteBytes(bytes.AsSpan(), i);
                        if (mode == "handle")
                        {
                            using var h = CreateFileW(temp, 0x40010000, 0, IntPtr.Zero, 1, 0x40000000, IntPtr.Zero);
                            if (h.IsInvalid) throw new Win32Exception();
                            await RandomAccess.WriteAsync(h, bytes, 0);
                            long start = Stopwatch.GetTimestamp();
                            await Rename(() => { if (!SetFileInformationByHandle(h, 3, info, info.Length)) throw new Win32Exception(); });
                            Interlocked.Add(ref ticks, Stopwatch.GetTimestamp() - start);
                        }
                        else
                        {
                            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true))
                                await output.WriteAsync(bytes);
                            long start = Stopwatch.GetTimestamp();
                            await Rename(() =>
                            {
                                if (mode == "managed") File.Move(temp, target, true);
                                else if (!MoveFileExW(temp, target, 1)) throw new Win32Exception();
                            });
                            Interlocked.Add(ref ticks, Stopwatch.GetTimestamp() - start);
                        }
                    }
                    if (!File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) throw new InvalidDataException();
                }
                var kernel = p.PrivilegedProcessorTime;
                var cpu = p.TotalProcessorTime;
                var sw = Stopwatch.StartNew();
                await Task.WhenAll(Enumerable.Range(0,workers).Select(i=>Task.Run(()=>Work(i))));
                Console.WriteLine($"{round},{mode},{workers},{workers*iterations},{sw.ElapsedMilliseconds},{(long)(p.PrivilegedProcessorTime-kernel).TotalMilliseconds},{(long)(p.TotalProcessorTime-cpu).TotalMilliseconds},{(long)(ticks*1e6/Stopwatch.Frequency/(workers*iterations))},{retries}");
            }
        }
        finally { Directory.Delete(root, true); }
    }
}