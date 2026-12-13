using System.Reflection;
using FileStorage.Core;
using FileStorage.Core.Interfaces;
using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    private static FileStorageLog Journal(object storage) =>
        (FileStorageLog)storage.GetType().GetField("_log", Private).GetValue(storage);

    private static object IndexOf(FileStorageLog log) =>
        typeof(FileStorageLog).GetField("_scope", Private).GetValue(log);

    [Fact]
    public void FailedEvictionLeavesPendingEventsAvailableForRetry()
    {
        const string variable = "FILESTORAGE_StorageCacheCapacity";
        string previous = Environment.GetEnvironmentVariable(variable);
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable(variable, "1");
            using var factory = new FileStorageFactory(new FileStorageSettings(root), new FileStorageVirtual(), null);
            var first = factory.Get("first");
            var log = Journal(first);
            log.Write(EventType.FileSave, "before", 1, null);
            var directory = log.GetRootLogDir();
            var moved = directory + ".backup";
            Directory.Move(directory, moved);
            File.WriteAllText(directory, "block directory creation");
            try
            {
                Assert.ThrowsAny<IOException>(() => factory.Get("second"));
                Assert.Same(first, factory.Get("first"));
                Assert.True(log.IsExists("before"));
            }
            finally
            {
                File.Delete(directory);
                Directory.Move(moved, directory);
            }
            factory.Get("second");
            Assert.Equal("before", Assert.Single(first.GetLog(DateTime.MinValue, 10)).Id);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public void EvictionPreservesNamesOldReferencesAndPendingEvents()
    {
        const string variable = "FILESTORAGE_StorageCacheCapacity";
        string previous = Environment.GetEnvironmentVariable(variable);
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable(variable, "2");
            var settings = new FileStorageSettings(root);
            var directory = new FileStorageVirtual();
            using (var files = new FileStorageFactory(settings, directory, null))
            using (var folders = new FolderStorageFactory(settings, directory, null))
            {
                var first = files.Get(null);
                var second = files.Get("second");
                second.Save(new byte[] { 1 }, new string('b', 40));
                Assert.Single(second.GetLog(DateTime.MinValue, 10));
                Assert.Same(first, files.Get("Default"));
                files.Get("third");
                Assert.Null(IndexOf(Journal(second)));
                Assert.Single(Directory.GetFiles(Path.Combine(root, "second", "Log"), "*.log", SearchOption.AllDirectories));
                second.Save(new byte[] { 2 }, new string('c', 40));
                Assert.Same(second, files.Get("second"));
                Assert.Equal(2, second.GetLog(DateTime.MinValue, 10).Count);
                Assert.Equal(new[] { "Default", "second", "third" }, files.GetNames());
                Assert.Contains(second, files.GetAll());

                var folder = folders.Get("images");
                var info = new FolderStorageInfo { FolderId = "photos", FileId = new string('d', 40) };
                folder.Save(new byte[] { 3 }, info);
                folders.Create("other");
                folders.Get("more");
                Assert.Equal(info.FolderId, Assert.Single(folder.GetLog(DateTime.MinValue, 10)).FolderId);
                Assert.Same(folder, folders.Get("images"));

                Parallel.For(0, 100, i =>
                {
                    files.Get("group" + i % 5);
                    Journal(second).Write(EventType.FileSave, "key" + i, 1, null);
                });
            }
            using var reopened = new FileStorageFactory(settings, directory, null);
            Assert.Equal(102, reopened.Get("second").GetLog(DateTime.MinValue, 200).Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public void HistoryIsLoadedOnDemandAndReleasedWhenIdle()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using (var seed = new FileStorageLog(root))
            {
                for (int i = 0; i < 4096; i++)
                    seed.Write(EventType.FileSave, "file" + i, i, null);
                Assert.Single(Directory.GetFiles(root, "*.log", SearchOption.AllDirectories));
                Assert.Null(IndexOf(seed));
            }
            using var log = new FileStorageLog(root);
            log.Write(EventType.FileSave, "new", 1, null);
            Assert.Null(IndexOf(log));
            Assert.NotNull(log.GetDateById("file4095"));
            Assert.NotNull(IndexOf(log));
            Assert.Equal(4097, log.GetAll().Count);
            typeof(FileStorageLog).GetField("_lastQuery", Private).SetValue(log, Environment.TickCount64 - 301000);
            typeof(FileStorageLog).GetMethod("Maintain", Private).Invoke(log, null);
            Assert.Null(IndexOf(log));
            Assert.True(log.IsExists("new"));
            Assert.Equal(4097, log.GetChangedIds(DateTime.MinValue, 5000).Count);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
