using FileStorage.Core;
using System.Diagnostics.Metrics;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private static MeterListener ObserveWindows(string counter, Action observed)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter.Name == "FileStorage.Core.Publication" && instrument.Name == counter)
                self.EnableMeasurementEvents(instrument, observed);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, state) =>
        {
            // Release the test lock or cancel exactly once, even if a later request retries too.
            if (counter != "handle_moves") listener.DisableMeasurementEvents(instrument);
            ((Action)state)();
        });
        listener.Start();
        return listener;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task BusyDestinationRetriesOnlyFailedOperation(bool folder, bool exclusive)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        string id = new string('a', 40);
        var info = new FolderStorageInfo { FileId = id, FolderId = new string('b', 40) };
        try
        {
            var index = new FileStorageVirtual();
            using var files = new Core.FileStorage("docs", settings, index, new Logger());
            using var folders = new FolderStorage("dirs", settings, index, new Logger());
            Task Save(byte[] data) => folder ? folders.SaveAsync(data, info) : files.SaveAsync(data, id);
            await Save(new byte[] { 1, 2, 3 });
            string target = folder ? folders.GetFullFileName(info) : files.GetFullFileName(id);
            using var locked = File.Open(target, FileMode.Open, FileAccess.Read, exclusive ? FileShare.None : FileShare.Read);
            int retries = 0;
            using var listener = ObserveWindows(exclusive ? "comparison_retries" : "rename_retries", () =>
            {
                Interlocked.Increment(ref retries);
                locked.Dispose();
            });
            var data = new byte[] { 4, 5, 6 };
            await Save(data);
            Assert.InRange(retries, 1, 5);
            Assert.Equal(data, File.ReadAllBytes(target));
            Assert.Equal(target, Assert.Single(index.GetFileNames(0, 10)));
            Journal(folder ? (object)folders : files).Flush();
            Assert.Equal(2, Directory.GetFiles(root, "*.log", SearchOption.AllDirectories).SelectMany(File.ReadLines).Count());
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void SynchronousRenameCanRecoverFromSharingConflict()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithPublicationDirectory(root =>
        {
            string target = Path.Combine(root, "target");
            string temp = Path.Combine(root, "replacement.tmp");
            File.WriteAllText(target, "before");
            File.WriteAllText(temp, "after");
            var index = new FileStorageVirtual();
            index.Add(target);
            index.Add(temp);
            using var locked = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var listener = ObserveWindows("rename_retries", locked.Dispose);
            index.Move(temp, target);
            Assert.Equal("after", File.ReadAllText(target));
            Assert.Equal(target, Assert.Single(index.GetFileNames(0, 10)));
            Assert.False(File.Exists(temp));
        });
    }

    [Fact]
    public async Task ReadOnlyDestinationIsNeverOverridden()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var storage = new Core.FileStorage("docs", new FileStorageSettings(root), new FileStorageVirtual(), new Logger());
            string id = new string('b', 40);
            var original = new byte[] { 1, 2, 3 };
            await storage.SaveAsync(original, id);
            string target = storage.GetFullFileName(id);
            var attributes = File.GetAttributes(target);
            File.SetAttributes(target, attributes | FileAttributes.ReadOnly);
            try
            {
                var error = await Record.ExceptionAsync(() => storage.SaveAsync(new byte[] { 4, 5 }, id));
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
                Assert.Equal(original, File.ReadAllBytes(target));
                Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));
                Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
                Assert.Single(storage.GetLog(DateTime.MinValue, 10));
            }
            finally { File.SetAttributes(target, attributes); }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CancellationWhileWaitingForRenameKeepsOldFileAndEvent()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var settings = new FileStorageSettings(root);
        settings.Compression.Enabled = false;
        string id = new string('f', 40);
        try
        {
            using var storage = new Core.FileStorage("docs", settings, new FileStorageVirtual(), new Logger());
            var original = new byte[] { 1, 2, 3 };
            await storage.SaveAsync(original, id);
            string target = storage.GetFullFileName(id);
            using var locked = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var cancel = new CancellationTokenSource();
            using var listener = ObserveWindows("rename_retries", cancel.Cancel);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                storage.SaveAsync(new byte[] { 7, 8, 9, 10 }, id, cancel.Token));
            Assert.Equal(original, File.ReadAllBytes(target));
            Assert.Equal(original.Length, Assert.Single(storage.GetLog(DateTime.MinValue, 10)).Size);
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task HandleReplacementDoesNotRewriteIdenticalContent()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new FileStorageSettings(root);
            settings.Compression.Enabled = false;
            using var storage = new Core.FileStorage("docs", settings, new FileStorageVirtual(), new Logger());
            string id = new string('e', 40);
            int count = 0;
            using var listener = ObserveWindows("handle_moves", () => Interlocked.Increment(ref count));
            var data = new byte[65537];
            await storage.SaveAsync(data, id);
            var initial = count;
            await storage.SaveAsync(data, id);
            Assert.Equal(initial, count);
            data[^1] = 1;
            await storage.SaveAsync(data, id);
            Assert.Equal(data, File.ReadAllBytes(storage.GetFullFileName(id)));
            Assert.InRange(count, 0, 2); // Handle rename is optional for long paths and unsupported volumes.
            Journal(storage).Flush();
            Assert.Equal(2, Directory.GetFiles(root, "*.log", SearchOption.AllDirectories).SelectMany(File.ReadLines).Count());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}