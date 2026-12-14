using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using FileStorage.Contracts.Rest.Impl.FileStorage;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public Task LockedCheckpointKeepsTheLastAcknowledgedBlock() => WithUploadRoot(async root =>
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] prefix = new byte[131072];
        new Random(26).NextBytes(prefix);
        var tail = new byte[prefix.Length];
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', prefix));
            var json = Assert.Single(Directory.GetFiles(Stage(root), "*.json"));
            var original = File.ReadAllBytes(json);
            using (File.Open(json, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(503, await Block(http, 'a', tail, false, prefix));
            Assert.Equal(original, File.ReadAllBytes(json));
            Assert.Empty(Directory.GetFiles(Stage(root), "*.new"));
            Assert.True(prefix.SequenceEqual(File.ReadAllBytes(Path.ChangeExtension(json, ".part"))));
        }, root);
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            Assert.Equal(200, await Block(http, 'a', tail, true, prefix));
            var client = new FileStorageRestService(endpoint);
            using var output = new MemoryStream();
            await client.WriteToStreamAsync(new string('a', 40), null, output);
            Assert.True(prefix.Concat(tail).SequenceEqual(output.ToArray()));
        }, root);
    });

    [Fact]
    public Task FullReceiptStoreRetiresOnlyOneOldestReceiptPerAdmission() => WithUploadRoot(async root =>
    {
        // Seed the durable store directly so the test does not require thousands of POSTs.
        Directory.CreateDirectory(Stage(root));
        var expires = DateTime.UtcNow.AddMinutes(10).Ticks;
        using (var file = File.Create(Path.Combine(Stage(root), "receipts.v1")))
        {
            var record = new byte[4096];
            SHA256.HashData(new byte[] { 1 }).CopyTo(record, 32);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(64), 1);
            for (int i = 0; i < 8192 + 128; i++)
            {
                if (i < 3)
                {
                    char key = (char)('a' + i);
                    SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                        new[] { "Default", null, new string(key, 40), new string(key, 64) })).CopyTo(record, 0);
                }
                else BinaryPrimitives.WriteInt32LittleEndian(record, i);
                BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(72), expires + i);
                SHA256.HashData(record.AsSpan(0, 80), record.AsSpan(80, 32));
                file.Write(record);
            }
        }
        await WithHttp(async endpoint =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(endpoint.Host) };
            var bytes = new byte[] { 2 };
            Assert.Equal(200, await Block(http, 'd', bytes, true));
            Assert.Equal(409, await Block(http, 'b', bytes, true));
            Assert.Equal(200, await Block(http, 'a', bytes, true));
            Assert.Equal(409, await Block(http, 'c', bytes, true));
            Assert.Equal(200, await Block(http, 'b', bytes, true));
        }, root);
    });
}
