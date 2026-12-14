using FileStorage.Core.Helpers;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    public sealed partial class HttpUploadSessions
    {
        private const string DirectoryName = ".fs-http-v1";

        internal void Initialize(string root)
        {
            string directory = Path.GetFullPath(Path.Combine(root, DirectoryName));
            lock (_sessions)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(HttpUploadSessions));
                if (_lease != null)
                {
                    if (_directory != directory) throw new InvalidOperationException("Inconsistent storage roots");
                    return;
                }
                Directory.CreateDirectory(directory);
                _directory = directory;
                _lease = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                try { OpenReceipts(); OpenGroups(); Recover(); }
                catch
                {
                    CloseFiles();
                    _lease = null;
                    _sessions.Clear();
                    _pending = 0;
                    _reserved = 0;
                    throw;
                }
            }
        }

        private static void SaveCheckpoint(string path, Checkpoint value)
        {
            // The payload is durable before we create its receipt. Flush the complete
            // metadata file once, before committing .json or publishing the payload.
            using var timing = UploadMetrics.Measure(UploadMetrics.Checkpoint);
            var source = path + (value.Complete ? ".done" : ".new");
            var target = path + ".json";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            using (var native = !value.Complete && WindowsRename.Supports(target)
                ? WindowsRename.TryOpenWriter(source, asyncIO: false) : null)
            using (var fallback = native == null ? new FileStream(source, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1) : null)
            {
                var stream = native ?? fallback;
                stream.Write(bytes);
                stream.Flush(true);
                if (value.Complete || (native != null && WindowsRename.Rename(native.SafeFileHandle, target))) return;
            }
            File.Move(source, target, true);
        }

        private static bool ValidCheckpoint(Checkpoint value) =>
            value != null && value.Expires > DateTime.UtcNow &&
            value.FirstLength > 0 && value.FirstLength <= 16 * MiB && value.Offset >= value.FirstLength &&
            value.LastStart >= 0 && value.LastStart < value.Offset && value.Offset - value.LastStart <= 16 * MiB &&
            value.Chain?.Length == 64 && value.FirstHash?.Length == 64 && value.LastHash?.Length == 64;

        private static Checkpoint Read(string path, bool complete)
        {
            if (!File.Exists(path)) return null;
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > 4096) return null;
                var value = JsonSerializer.Deserialize<Checkpoint>(stream);
                return ValidCheckpoint(value) && value.Complete == complete ? value : null;
            }
            catch (JsonException) { return null; }
        }

        private void Recover()
        {
            // Derive paths only from owned, fixed-format filenames. Metadata never supplies a path.
            var keys = Directory.EnumerateFiles(_directory).Select(Path.GetFileName)
                .Where(x => x.Length > 64 && x[64] == '.' && x.Substring(64) is
                    ".new" or ".part" or ".part.zip.tmp" or ".json" or ".done")
                .Select(x => x.Substring(0, 64)).Where(x => x.All(Uri.IsHexDigit)).Distinct().ToArray();
            foreach (var key in keys)
            {
                var path = Path.Combine(_directory, key);
                File.Delete(path + ".new");
                File.Delete(path + ".part.zip.tmp");
                if (_sessions.TryGetValue(key, out var group) && group.Pair >= 0) continue;
                bool exists = File.Exists(path + ".part");
                var saved = exists ? Read(path + ".json", false) : Read(path + ".done", true);
                if (saved == null || (exists && new FileInfo(path + ".part").Length < saved.Offset))
                {
                    DeleteFiles(path);
                    continue;
                }
                if (exists)
                {
                    File.Delete(path + ".done");
                    Truncate(path, saved.Offset);
                    _pending++;
                    _reserved = checked(_reserved + saved.Offset);
                }
                else File.Delete(path + ".json");
                _sessions.Add(key, new Session { Saved = saved, Recovered = exists, Reserved = exists ? saved.Offset : 0 });
            }
        }

        // Verify restored data once, outside the registry lock. FS-14 sends fixed-size non-final blocks.
        private static async Task<bool> VerifyPrefix(string path, Checkpoint saved, CancellationToken token)
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length != saved.Offset) return false;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                string chain = "";
                while (file.Position < saved.Offset)
                {
                    int remaining = saved.FirstLength;
                    while (remaining > 0)
                    {
                        int n = await file.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, 65536)), token);
                        if (n == 0) return false;
                        sha.AppendData(buffer, 0, n);
                        remaining -= n;
                    }
                    chain = Chain(chain, Convert.ToHexString(sha.GetHashAndReset()));
                }
                return chain == saved.Chain;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        private static void Truncate(string path, long offset)
        {
            using var file = File.Open(path + ".part", FileMode.Open, FileAccess.Write, FileShare.Read);
            if (file.Length > offset)
            {
                file.SetLength(offset);
                file.Flush(true);
            }
        }

        private static void DeleteFiles(string path)
        {
            File.Delete(path + ".done");
            File.Delete(path + ".json");
            File.Delete(path + ".new");
            File.Delete(path + ".part.zip.tmp");
            File.Delete(path + ".part");
        }

        // Keep the accepted prefix (or completion receipt) if a file is temporarily busy.
        // Rollback can be retried by the next request or sweep without giving up the quota.
        private static void CleanWorkspace(string path, Checkpoint saved)
        {
            if (saved.Complete)
            {
                File.Delete(path + ".json");
                File.Delete(path + ".part.zip.tmp");
                return;
            }
            File.Delete(path + ".new");
            File.Delete(path + ".done");
            File.Delete(path + ".part.zip.tmp");
            Truncate(path, saved.Offset);
        }

        private void ReleaseReservation(Session state)
        {
            long keep = state.Saved is { Complete: false } ? state.Saved.Offset : 0;
            _reserved -= state.Reserved - keep;
            state.Reserved = keep;
        }

        private bool TryRepair(string key, Session state)
        {
            if (state.Saved == null) return false;
            try
            {
                RollbackPage(state);
                CleanWorkspace(Path.Combine(_directory, key), state.Saved);
                ReleaseReservation(state);
                state.CleanupPending = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        private void Finish(string key, Session state, Checkpoint before, bool touched, bool archive)
        {
            string path = Path.Combine(_directory, key);
            bool cleaned = false;
            try
            {
                if (state.Saved == null)
                {
                    ReleasePair(state);
                    ReleaseSlot(state);
                    if (touched || before != null) DeleteFiles(path);
                }
                else if (state.Saved != before)
                {
                    if (state.Dirty >= 0)
                    {
                        state.Active = state.Dirty;
                        state.Dirty = -1;
                    }
                    if (state.Saved.Complete)
                    {
                        if (before != null && state.Pair < 0) File.Delete(path + ".json");
                        if (archive) File.Delete(path + ".part.zip.tmp");
                    }
                }
                else if (touched && !before.Complete)
                {
                    RollbackPage(state);
                    CleanWorkspace(path, before);
                }
                cleaned = true;
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                // A failed cleanup must not replace the original HTTP response with 500.
            }
            finally
            {
                lock (_sessions)
                {
                    if (before?.Complete != true && state.Saved?.Complete == true) _pending--;
                    if (cleaned)
                    {
                        ReleaseReservation(state);
                        if (state.Saved == null)
                        {
                            _sessions.Remove(key);
                            _pending--;
                        }
                    }
                    else state.CleanupPending = true;
                    state.Busy = false;
                    if (--_busy == 0 && _disposed) CloseFiles();
                }
            }
        }

        // Cache a bounded selection, not the result of eviction. A replay, expiry or
        // new upload with the same key can intervene between admissions.
        private readonly Queue<KeyValuePair<string, Session>> _oldest = new();

        private bool MakeRoom()
        {
            int limit = _pendingLimit + 8192;
            if (_sessions.Count < limit) return true;
            bool refreshed = false;
            while (_sessions.Count >= limit)
            {
                if (!_oldest.TryDequeue(out var pair))
                {
                    if (refreshed) return false;
                    refreshed = true;
                    foreach (var item in _sessions.Where(p => !p.Value.Busy && p.Value.Saved?.Complete == true)
                        .OrderBy(x => x.Value.Saved.Expires).Take(256))
                        _oldest.Enqueue(item);
                    continue;
                }
                if (_sessions.TryGetValue(pair.Key, out var current) && current == pair.Value &&
                    !current.Busy && current.Saved?.Complete == true)
                    Remove(pair.Key, current);
            }
            return true;
        }

        private void Remove(string key, Session state)
        {
            try
            {
                var path = Path.Combine(_directory, key);
                if (state.Pair >= 0)
                {
                    ReleasePair(state);
                    if (state.CleanupPending || state.Saved?.Complete != true) DeleteFiles(path);
                }
                else if (state.Slot >= 0)
                {
                    ReleaseSlot(state);
                    if (state.CleanupPending) DeleteFiles(path);
                }
                else if (state.Saved?.Complete == true && !state.CleanupPending) File.Delete(path + ".done");
                else DeleteFiles(path);
                _sessions.Remove(key);
                if (state.Saved?.Complete != true) _pending--;
                _reserved -= state.Reserved;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                state.CleanupPending = true; // Keep charging disk space until a later sweep succeeds.
            }
        }

        private void Sweep()
        {
            lock (_sessions)
            {
                if (_disposed) return;
                var now = DateTime.UtcNow;
                foreach (var pair in _sessions.Where(p => !p.Value.Busy &&
                    (p.Value.CleanupPending || p.Value.Saved.Expires <= now)).ToArray())
                {
                    if (pair.Value.Saved == null || pair.Value.Saved.Expires <= now) Remove(pair.Key, pair.Value);
                    else TryRepair(pair.Key, pair.Value);
                }
            }
        }

        public void Dispose()
        {
            _sweep.Dispose();
            lock (_sessions)
            {
                _disposed = true;
                if (_busy == 0) CloseFiles();
            }
        }
    }
}
