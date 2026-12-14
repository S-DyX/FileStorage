using FileStorage.Core;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    public void FailedMovePreservesBothIndexEntriesAndRetryReplacesOnce() => WithPublicationDirectory(root =>
    {
        var index = new FileStorageVirtual();
        string source = Path.Combine(root, "new.tmp");
        string target = Path.Combine(root, "published");
        File.WriteAllText(target, "before");
        index.Add(target);
        index.Add(source);
        Assert.ThrowsAny<IOException>(() => index.Move(source, target));
        Assert.Equal("before", File.ReadAllText(target));
        Assert.Equal(2, index.GetCount());

        File.WriteAllText(source, "after");
        index.Move(source, target);
        Assert.Equal("after", File.ReadAllText(target));
        Assert.Equal(target, Assert.Single(index.GetFileNames(0, 10)));
        Assert.False(File.Exists(source));
    });

    [Fact]
    public async Task ConcurrentReadersSeeOnlyCompleteVersions()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        string id = new string('e', 40);
        try
        {
            using var storage = new Core.FileStorage("docs", settings, new FileStorageVirtual(), new Logger());
            byte[] a = new byte[65537], b = Enumerable.Repeat((byte)23, a.Length).ToArray();
            await storage.SaveAsync(a, id);
            string path = storage.GetFullFileName(id);
            async Task ReadVersion()
            {
                using var buffer = new MemoryStream(a.Length);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, true);
                await stream.CopyToAsync(buffer);
                Assert.Equal(a.Length, buffer.Length);
                Assert.True(buffer.GetBuffer().AsSpan().SequenceEqual(a) ||
                    buffer.GetBuffer().AsSpan().SequenceEqual(b));
            }

            for (int i = 0; i < 32; i++)
            {
                byte[] previous = i % 2 == 0 ? a : b;
                byte[] next = i % 2 == 0 ? b : a;
                var writing = storage.SaveAsync(next, id);
                do { await ReadVersion(); } while (!writing.IsCompleted);
                try { await writing; }
                catch (Exception ex) when (OperatingSystem.IsWindows() &&
                    (ex.HResult == unchecked((int)0x80070005) || ex.HResult == unchecked((int)0x80070020)))
                {
                    // Windows can deny the rename even when the reader allows delete sharing.
                    Assert.Equal(previous, File.ReadAllBytes(path));
                    Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
                    await storage.SaveAsync(next, id);
                }
                Assert.Equal(next, File.ReadAllBytes(path));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LockedDestinationKeepsPreviousVersionAndJournalUntilRetry()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        string id = new string('d', 40);
        var index = new FileStorageVirtual();
        try
        {
            using var storage = new Core.FileStorage("data", settings, index, new Logger());
            var original = new byte[] { 1, 2, 3 };
            var updated = new byte[] { 7, 8, 9, 10 };
            await storage.SaveAsync(original, id);
            string path = storage.GetFullFileName(id);
            using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failure = await Record.ExceptionAsync(() => storage.SaveAsync(updated, id));
                Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
                Assert.Equal(original, File.ReadAllBytes(path));
                Assert.Equal(path, Assert.Single(index.GetFileNames(0, 10)));
                Assert.Equal(original.Length, Assert.Single(storage.GetLog(DateTime.MinValue, 10)).Size);
                Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
            }
            await storage.SaveAsync(updated, id);
            Assert.Equal(updated, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(index.GetFileNames(0, 10)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void JournalCanRetryWhenItsDirectoryIsRestored() => WithPublicationDirectory(root =>
    {
        using (var storage = new Core.FileStorage("docs", new FileStorageSettings(root), new FileStorageVirtual(), new Logger()))
        {
            var log = Journal(storage);
            string directory = log.GetRootLogDir();
            Directory.Delete(directory);
            File.WriteAllText(directory, "blocked");
            try
            {
                log.Write(Core.Interfaces.EventType.FileSave, "entry", 123, null);
                Assert.ThrowsAny<IOException>(() => log.Flush());
            }
            finally { File.Delete(directory); }
            log.Flush();
            log.Flush();
            Assert.Single(Directory.GetFiles(directory, "*.log", SearchOption.AllDirectories).SelectMany(File.ReadLines));
        }
        using var reopened = new Core.FileStorage("docs", new FileStorageSettings(root), new FileStorageVirtual(), new Logger());
        Assert.Equal(123, Assert.Single(reopened.GetLog(DateTime.MinValue, 10)).Size);
    });

    [Fact]
    public async Task PublicationSurvivesFailingMetricsObserverAndReopensWithCorrectLength()
    {
        using var observer = new MeterListener();
        var seen = new ConcurrentDictionary<string, int>();
        observer.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "FileStorage.Core.Publication")
                listener.EnableMeasurementEvents(instrument);
        };
        observer.SetMeasurementEventCallback<double>((instrument, value, tags, state) =>
        {
            seen.AddOrUpdate(instrument.Name, 1, (_, n) => n + 1);
            throw new InvalidOperationException("Simulated telemetry failure");
        });
        observer.Start();

        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Compression.CompressUnknown = true;
        var id = new string('c', 40);
        var bytes = new byte[65537];
        new Random(23).NextBytes(bytes);
        try
        {
            using (var storage = new Core.FileStorage("data", settings, new FileStorageVirtual(), new Logger()))
            {
                await storage.SaveAsync(new byte[131072], id);
                string target = storage.GetFullFileName(id);
                Assert.True(File.Exists(target + ".zip"));
                var saved = await storage.SaveStreamAsync(new MemoryStream(bytes), id);
                Assert.Equal(bytes.Length, saved.Length);
                Assert.False(File.Exists(target + ".zip"));
                Assert.Equal(bytes, File.ReadAllBytes(target));
                Journal(storage).Flush();
            }
            using var reopened = new Core.FileStorage("data", settings, new FileStorageVirtual(), new Logger());
            Assert.Contains(reopened.GetLog(DateTime.MinValue, 10), e => e.Id == id && e.Size == bytes.Length);
            Assert.Equal(bytes, File.ReadAllBytes(reopened.GetFullFileName(id)));
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
            foreach (string stage in new[] { "file_move", "index_update", "journal_write", "journal_batch" })
                Assert.Contains(stage, seen.Keys);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void WithPublicationDirectory(Action<string> test)
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        try { test(root); }
        finally { Directory.Delete(root, true); }
    }
}