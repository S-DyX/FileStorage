using FileStorage.Contracts.Rest.Impl.FileStorage;
using Newtonsoft.Json;
using System.Reflection;
using System.Text;

static class RangeBench
{
    internal static void Run()
    {
        var reader = typeof(AsyncTcpStorageClient).Assembly.GetType("FileStorage.Contracts.Rest.Impl.FileStorage.TcpFrameReader", true);
        Console.WriteLine("size,json_bytes,parser,iterations,allocated_bytes_per_read");
        foreach (int size in new[] {4096, 16384, 48000})
        {
            var data = new byte[size];
            new Random(size).NextBytes(data);
            var json = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new TcpCommonMessage {
                RequestId = "r", Type = TcpMessageType.Read, ReadCommand = new ReadMessage {
                    FileId = new string('a', 40), Content = data, IsPartial = true, Offset = 7 }
            }));
            if (json.Length > 65536) throw new InvalidDataException();
            foreach (var name in new[] {"Deserialize", "DeserializeRange"})
            {
                var decode = reader.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
                    .CreateDelegate<Func<byte[], int, TcpCommonMessage>>();
                void Check()
                {
                    var reply = decode(json, json.Length);
                    if (!data.AsSpan().SequenceEqual(reply.ReadCommand.Content) || !reply.ReadCommand.IsPartial ||
                        reply.ReadCommand.Offset != 7 || reply.RequestId != "r") throw new InvalidDataException();
                }
                for (int i = 0; i < 100; i++) Check();
                const int iterations = 2000;
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < iterations; i++) Check();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                Console.WriteLine($"{size},{json.Length},{name},{iterations},{bytes / iterations}");
            }
        }
    }
}
