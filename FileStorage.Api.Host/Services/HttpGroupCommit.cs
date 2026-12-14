using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    public sealed partial class HttpUploadSessions
    {
        // At most one outstanding entry per admitted request. No timer or permanent
        // worker. The next group forms while the preceding disk barrier is in flight.
        private sealed class CommitQueue
        {
            private sealed class Batch
            {
                internal readonly List<(long Offset, byte[] Buffer)> Writes = new();
                internal readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            private static readonly byte[] EmptyPair = new byte[PairSize];
            private readonly FileStream _file;
            private Batch _pending;
            private bool _running;

            private readonly DiskWorkers _workers;

            internal CommitQueue(FileStream file, DiskWorkers workers)
            {
                _file = file;
                _workers = workers;
            }

            internal Task Commit(long offset, byte[] buffer)
            {
                Task completion;
                lock (this)
                {
                    _pending ??= new Batch();
                    _pending.Writes.Add((offset, buffer));
                    completion = _pending.Done.Task;
                    if (_running) return completion;
                    _running = true;
                }

                // A woken worker can take the batch immediately. Other callers
                // may join it even before Enqueue returns, including on failure.
                try { _workers.Enqueue(Drain); }
                catch (Exception error)
                {
                    Batch failed;
                    lock (this)
                    {
                        failed = _pending;
                        _pending = null;
                        _running = false;
                    }
                    failed.Done.SetException(error);
                }
                return completion;
            }

            // Rollback and eviction can race the writer on other pages. Serialize
            // access to the stream without holding the admission lock in Drain.
            internal void Clear(int offset, int size)
            {
                lock (_file)
                {
                    RandomAccess.Write(_file.SafeFileHandle, EmptyPair.AsSpan(0, size), offset);
                    _file.Flush(true);
                }
            }

            private void Drain()
            {
                while (true)
                {
                    Batch batch;
                    lock (this)
                    {
                        batch = _pending;
                        if (batch == null) { _running = false; return; }
                        _pending = null;
                    }
                    try
                    {
                        UploadMetrics.Timing timing;
                        lock (_file)
                        {
                            foreach (var item in batch.Writes)
                                RandomAccess.Write(_file.SafeFileHandle, item.Buffer.AsSpan(0, SlotSize), item.Offset);
                            timing = UploadMetrics.Measure(UploadMetrics.GroupFlush);
                            _file.Flush(true);
                        }
                        timing.Dispose();
                        UploadMetrics.GroupRecords.Add(batch.Writes.Count);
                        batch.Done.SetResult(true);
                    }
                    catch (Exception error) { batch.Done.SetException(error); }
                }
            }
        }

        // Two independent pages per session. A new block never overwrites the last
        // acknowledged prefix. A final intent counts only once the .part has gone.
        private const int PairSize = SlotSize * 2;
        private const int DigestStart = SlotSize - 32;
        private readonly Stack<int> _available = new();
        private int _pairs;
        private FileStream _groups;
        private CommitQueue _commits, _smallCommits;
        private readonly bool? _groupMode = bool.TryParse(
            Environment.GetEnvironmentVariable("FILESTORAGE_HttpUploadGroupCommit"), out var mode) ? mode : null;

        private static void EncodePage(Span<byte> page, string key, Checkpoint value)
        {
            page.Clear();
            Convert.FromHexString(key).CopyTo(page);
            var json = JsonSerializer.SerializeToUtf8Bytes(value);
            BinaryPrimitives.WriteInt32LittleEndian(page.Slice(32), json.Length);
            json.CopyTo(page.Slice(36, DigestStart - 36));
            SHA256.HashData(page.Slice(0, DigestStart), page.Slice(DigestStart));
        }

        private static (string Key, Checkpoint Value) ReadPage(ReadOnlySpan<byte> page)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(page.Slice(32));
            if (length <= 0 || length > DigestStart - 36) return default;
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(page.Slice(0, DigestStart), digest);
            if (!digest.SequenceEqual(page.Slice(DigestStart))) return default;
            try
            {
                var value = JsonSerializer.Deserialize<Checkpoint>(page.Slice(36, length));
                if (!ValidCheckpoint(value)) return default;
                return (Convert.ToHexString(page.Slice(0, 32)), value);
            }
            catch (JsonException) { return default; }
        }

        private async Task CommitCheckpoint(string key, string path, Session state, Checkpoint value)
        {
            if (state.Pair < 0 && state.Saved == null && (_groupMode ?? Volatile.Read(ref _busy) > 1))
            {
                lock (_sessions)
                {
                    if (_available.TryPop(out int free)) state.Pair = free;
                    else if (_pairs < SlotCount) state.Pair = _pairs++;
                }
            }
            if (state.Pair < 0)
            {
                SaveCheckpoint(path, value);
                return;
            }

            using var timing = UploadMetrics.Measure(UploadMetrics.Checkpoint);
            var page = ArrayPool<byte>.Shared.Rent(SlotSize);
            try
            {
                EncodePage(page.AsSpan(0, SlotSize), key, value);
                state.Dirty = 1 - state.Active;
                // Cancellation after enqueue must not return a pooled buffer, remove
                // the part, or reuse the page until the entire batch has settled.
                await _commits.Commit(state.Pair * PairSize + state.Dirty * SlotSize, page);
            }
            finally { ArrayPool<byte>.Shared.Return(page); }
        }

        private void RollbackPage(Session state)
        {
            if (state.Dirty < 0) return;
            _commits.Clear(state.Pair * PairSize + state.Dirty * SlotSize, SlotSize);
            state.Dirty = -1;
        }

        private void ReleasePair(Session state)
        {
            if (state.Pair < 0) return;
            if (state.Saved == null || state.CleanupPending || state.Saved.Expires > DateTime.UtcNow)
                _commits.Clear(state.Pair * PairSize, PairSize);
            lock (_sessions)
            {
                _available.Push(state.Pair);
                state.Pair = -1;
                state.Dirty = -1;
            }
        }

        private void OpenGroups()
        {
            _groups = new FileStream(Path.Combine(_directory, "checkpoints.v1"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.RandomAccess);
            _commits = new CommitQueue(_groups, _disk);
            long length = _groups.Length;
            if (length > SlotCount * PairSize) throw new InvalidDataException("Invalid checkpoint file size");
            // Re-establish durability before replaying a complete page left by a killed process.
            if (length != 0) _groups.Flush(true);
            var buffer = new byte[PairSize];
            _pairs = 0;
            while (_groups.Position < length)
            {
                int filled = 0;
                while (filled < PairSize && _groups.Position < length)
                {
                    int n = _groups.Read(buffer, filled, PairSize - filled);
                    if (n == 0) throw new EndOfStreamException();
                    filled += n;
                }
                buffer.AsSpan(filled).Clear();
                if (!RestorePair(_pairs, buffer)) _available.Push(_pairs);
                _pairs++;
            }
        }

        private bool RestorePair(int pair, byte[] buffer)
        {
            var a = ReadPage(buffer.AsSpan(0, SlotSize));
            var b = ReadPage(buffer.AsSpan(SlotSize));
            string key = a.Key ?? b.Key;
            if (key == null) return false;
            if (a.Key != null && b.Key != null && a.Key != b.Key)
                throw new InvalidDataException("Conflicting checkpoint keys");
            var path = Path.Combine(_directory, key);
            // An inaccessible part must not be mistaken for a successful publication.
            long length;
            try { length = new FileInfo(path + ".part").Length; }
            catch (FileNotFoundException) { length = -1; }
            bool exists = length >= 0;
            bool Usable(Checkpoint c) => c != null && c.Complete != exists && (!exists || c.Offset <= length);
            int active = Usable(b.Value) && (!Usable(a.Value) || b.Value.Offset > a.Value.Offset) ? 1 : 0;
            var saved = active == 0 ? a.Value : b.Value;
            if (!Usable(saved))
            {
                // Invalidate a failed publication before orphan cleanup removes the part.
                _commits.Clear(pair * PairSize, PairSize);
                return false;
            }
            if (exists)
            {
                var other = active == 0 ? b.Value : a.Value;
                if (other != null && !Usable(other))
                    _commits.Clear(pair * PairSize + (1 - active) * SlotSize, SlotSize);
                Truncate(path, saved.Offset);
                _pending++;
                _reserved = checked(_reserved + saved.Offset);
            }
            _sessions.Add(key, new Session { Pair = pair, Active = active, Saved = saved,
                Recovered = exists, Reserved = exists ? saved.Offset : 0 });
            return true;
        }
    }
}
