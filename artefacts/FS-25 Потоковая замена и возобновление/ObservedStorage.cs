using FileStorage.Core;
using System.Diagnostics;

// Opt-in for the crossover only. Core may call AddDirectory more often
// with an IFileStorageVirtual decorator. Both phases use the same decorator.
sealed class ObservedStorage : IFileStorageVirtual
{
    readonly FileStorageVirtual inner = new();
    long moves, ticks, deletes, directories;
    public string Values => $"{Interlocked.Read(ref moves)},{(long)(Interlocked.Read(ref ticks)*1e6/Stopwatch.Frequency)},{Interlocked.Read(ref deletes)},{Interlocked.Read(ref directories)}";

    public void Move(string from, string to)
    {
        long t = Stopwatch.GetTimestamp();
        inner.Move(from, to);
        Interlocked.Add(ref ticks, Stopwatch.GetTimestamp() - t);
        Interlocked.Increment(ref moves);
    }

    public void Delete(string fileName)
    {
        inner.Delete(fileName);
        Interlocked.Increment(ref deletes);
    }

    public void AddDirectory(string directory, bool createDirectory)
    {
        inner.AddDirectory(directory, createDirectory);
        if (createDirectory) Interlocked.Increment(ref directories);
    }

    public void Release(string fileName) => inner.Release(fileName);
    public bool Exists(string fileName) => inner.Exists(fileName);
    public void Add(string fileName) => inner.Add(fileName);
    public long GetCount() => inner.GetCount();
    public IEnumerable<string> GetFileNames(int offset, int count) => inner.GetFileNames(offset, count);
    public void DeleteDirectory(string directory) => inner.DeleteDirectory(directory);
    public long GetCount(string rootDirectory) => inner.GetCount(rootDirectory);
    public void Drop() => inner.Drop();
    public void ReleaseDirectory(string directory) => inner.ReleaseDirectory(directory);
}