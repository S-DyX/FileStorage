using System.Runtime.InteropServices;

// Current process only. PROCESS_HANDLE_SNAPSHOT_INFORMATION, Windows x64.
static class Handles
{
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process, int info, IntPtr data, int bytes, out int used);
    [DllImport("ntdll.dll")]
    static extern int NtQueryObject(IntPtr handle, int info, IntPtr data, int bytes, out int used);
    [DllImport("kernel32.dll")]
    static extern uint GetFileType(IntPtr handle);
    [DllImport("ws2_32.dll")]
    static extern int getsockopt(IntPtr socket, int level, int name, out int value, ref int length);

    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);

    // OBJECT_TYPES_INFORMATION: resolve kernel type indexes without touching live handles.
    static Dictionary<int,string> ReadTypes()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) throw new PlatformNotSupportedException();
        const int size = 1024 * 1024;
        var data = Marshal.AllocHGlobal(size);
        try
        {
            int status = NtQueryObject(IntPtr.Zero, 3, data, size, out int used);
            if (status != 0) throw new InvalidOperationException($"ObjectTypesInformation {status:X8}");
            var result = new Dictionary<int,string>();
            int count = Marshal.ReadInt32(data);
            int offset = 8;
            for (int i=0; i<count; i++)
            {
                if (offset > used-104) throw new InvalidDataException("Invalid object type record");
                var record = data + offset;
                int length = Marshal.ReadInt16(record);
                int capacity = Marshal.ReadInt16(record, 2);
                if (length <= 0 || length > capacity || offset + 104 + length > used)
                    throw new InvalidDataException("Invalid type name");
                result.Add(Marshal.ReadByte(record, 90), Marshal.PtrToStringUni(record+104, length/2));
                offset += 104 + ((capacity + 7) & ~7);
            }
            if (!result.ContainsValue("Thread") || !result.ContainsValue("File"))
                throw new InvalidDataException("Unsupported NT object layout");
            return result;
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    static readonly Dictionary<int,string> Types = ReadTypes();
    static readonly string[] Names = { "Socket", "Disk", "Pipe", "Char", "Event", "Thread", "Semaphore",
        "Mutant", "IoCompletion", "Section", "Process", "Token", "Key", "TpWorkerFactory", "Timer", "WaitCompletionPacket", "EtwRegistration", "IRTimer", "ALPC Port", "Other", "Gone" };
    // Count newly observed numeric handle values. Short lived and immediately reused
    // values can be missed, so these are sample deltas, not an allocation trace.
    static HashSet<IntPtr> lastEvents = new(), lastThreads = new();
    static int newEvents, newThreads;
    public static string Header(string side) => string.Join(",", Names.Select(n => side + "_" + n.Replace(" ", ""))) + $",{side}_exitedThreadHandles,{side}_new_events,{side}_new_threads";

    public static string Capture()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) throw new PlatformNotSupportedException();
        int bytes = 256 * 1024;
        int exited = 0;
        var counts = new int[Names.Length];
        while (true)
        {
            var data = Marshal.AllocHGlobal(bytes);
            try
            {
                int status = NtQueryInformationProcess(new IntPtr(-1), 51, data, bytes, out int used);
                if (status == unchecked((int)0xc0000004) && bytes < 16777216)
                {
                    bytes = Math.Max(bytes * 2, used);
                    continue;
                }
                if (status != 0) throw new InvalidOperationException($"ProcessHandleInformation {status:X8}");
                long count = Marshal.ReadInt64(data);
                if (count < 1 || count > (bytes - 16) / 40) throw new InvalidDataException("Invalid handle snapshot");
                var events = new HashSet<IntPtr>();
                var threads = new HashSet<IntPtr>();
                for (int i=0; i<count; i++)
                {
                    // A concurrently released handle can disappear before the type lookup.
                    var handle = Marshal.ReadIntPtr(data, 16 + 40*i);
                    string name;
                    try
                    {
                        name = Types.GetValueOrDefault(Marshal.ReadInt32(data, 16 + 40*i + 28), "Other");
                        if (name == "Thread" && GetExitCodeThread(handle, out uint code) && code != 259)
                            exited++;
                        if (name == "File")
                        {
                            int len = 4;
                            name = GetFileType(handle) switch
                            {
                                1 => "Disk",
                                2 => "Char",
                                3 => getsockopt(handle, 0xffff, 0x1008, out _, ref len) == 0 ? "Socket" : "Pipe",
                                _ => "Other"
                            };
                        }
                    }
                    catch (SEHException) { name = "Gone"; }
                    if (name == "Event") events.Add(handle);
                    if (name == "Thread") threads.Add(handle);
                    int index = Array.IndexOf(Names, name);
                    counts[index < 0 ? Names.Length-2 : index]++;
                }
                newEvents += events.Count(h => !lastEvents.Contains(h));
                newThreads += threads.Count(h => !lastThreads.Contains(h));
                lastEvents = events;
                lastThreads = threads;
                return string.Join(",", counts) + $",{exited},{newEvents},{newThreads}";
            }
            finally { Marshal.FreeHGlobal(data); }
        }
    }
}
