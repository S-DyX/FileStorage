using FileStorage.Core.Helpers;
using FileStorage.Core.Interfaces.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    /// <summary>Single-writer HTTP staging area with durable block receipts.</summary>
    public sealed partial class HttpUploadSessions : IDisposable
    {
        private const int MiB = 1024 * 1024;
        private sealed record Checkpoint(long Offset, long LastStart, string Chain, string LastHash,
            string FirstHash, int FirstLength, bool FirstFinal, bool Complete, DateTime Expires);

        private sealed class Session
        {
            public bool Busy, Recovered, CleanupPending;
            public long Reserved;
            public int Slot = -1;
            public int Pair = -1, Active = 1, Dirty = -1;
            public Checkpoint Saved;
        }

        private sealed class QuotaExceeded : Exception { }
        private readonly Dictionary<string, Session> _sessions = new();
        private readonly Timer _sweep;
        private readonly TimeSpan _sweepPeriod;
        private bool _sweepScheduled;
        private int _busy, _pending;
        // Serialize publication for the same file without queuing unrelated uploads behind it.
        private readonly SemaphoreSlim[] _publish = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly SemaphoreSlim _smallWrites = new(Limit("SmallParallel", 2, 512));
        private long _reserved;
        private bool _disposed;
        private string _directory;
        private FileStream _lease;
        private readonly int _limit = Limit("Parallel", 16, 512);
        private readonly int _pendingLimit = Limit("Sessions", 128, 4096);
        private readonly int _idle = Limit("IdleSeconds", 60, 86400);
        private readonly TimeSpan _ttl = TimeSpan.FromSeconds(Limit("SessionSeconds", 1800, 86400));
        private readonly long _quota = long.TryParse(Environment.GetEnvironmentVariable("FILESTORAGE_HttpUploadTempBytes"),
            out var bytes) && bytes > 0 ? bytes : 128L * 1024 * MiB;

        private static int Limit(string key, int fallback, int max) =>
            int.TryParse(Environment.GetEnvironmentVariable("FILESTORAGE_HttpUpload" + key), out var value)
                && value > 0 && value <= max ? value : fallback;

        public HttpUploadSessions()
        {
            _sweepPeriod = TimeSpan.FromSeconds(Math.Min(60, Math.Max(1, _ttl.TotalSeconds / 4)));
            // A lazily created singleton must not retain the first HTTP request's context.
            if (ExecutionContext.IsFlowSuppressed())
                _sweep = new Timer(_ => Sweep(), null, Timeout.Infinite, Timeout.Infinite);
            else
                using (ExecutionContext.SuppressFlow())
                    _sweep = new Timer(_ => Sweep(), null, Timeout.Infinite, Timeout.Infinite);
        }

        // Called under _sessions. Empty stores have no scheduled timer and a slow sweep
        // cannot queue overlapping callbacks. Finish re-arms cleanup after a busy upload.
        private void ScheduleSweep()
        {
            if (_disposed || _sweepScheduled || _sessions.Count == 0) return;
            _sweep.Change(_sweepPeriod, Timeout.InfiniteTimeSpan);
            _sweepScheduled = true;
        }

        private void Reserve(Session state, long bytes)
        {
            lock (_sessions)
            {
                if (bytes > _quota - _reserved) throw new QuotaExceeded();
                _reserved += bytes;
                state.Reserved += bytes;
            }
        }

        private static bool Valid(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 255 &&
            value != "." && value != ".." && value.IndexOfAny(new[] { '/', '\\', ':', '\0' }) < 0;

        // Keep the original append/close semantics. Limit memory held by concurrent request bodies.
        private readonly SemaphoreSlim _arrays = new(Limit("ArrayParallel", 4, 4));

        private SemaphoreSlim PublicationGate(string id) =>
            _publish[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(id) % _publish.Length];

        internal async Task<IActionResult> ReceiveArray(HttpRequest request, IFileStorageSettings settings, bool large, string storage, string folder, string id,
            Func<Core.Contracts.SaveFileRequest, CancellationToken, ValueTask> save,
            Func<string, string, Action<long>, UploadHeader, CancellationToken, Task> publish)
        {
            string hash = request.Headers["X-File-SHA256"];
            string session = Uri.UnescapeDataString(request.Headers["X-File-Session"].ToString());
            if (!Valid(storage) || storage.Equals(DirectoryName, StringComparison.OrdinalIgnoreCase) ||
                !Valid(id) || (folder != null && !Valid(folder)) || (session.Length > 0 && !Valid(session)) ||
                hash?.Length != 64 || request.ContentLength is not long length || length <= 0 ||
                length > Array.MaxLength || large != (length > 16 * MiB))
                return new BadRequestResult();

            if (large)
            {
                // Raise the MVC action's 16 MiB block limit only for a bounded array request.
                var limit = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = length;
            }

            var token = request.HttpContext.RequestAborted;
            var queued = UploadMetrics.Measure(UploadMetrics.Queue);
            await _arrays.WaitAsync(token);
            try
            {
                queued.Dispose();
                if (length >= MiB)
                    return await StageArray(request, settings, id, session, hash, length, publish, token);

                var bytes = ArrayPool<byte>.Shared.Rent((int)length);
                try
                {
                    if (!await ReadSmall(request.Body, bytes, (int)length, hash, token))
                        return new UnprocessableEntityResult();
                    var gate = PublicationGate(id);
                    var waiting = UploadMetrics.Measure(UploadMetrics.Gate);
                    await gate.WaitAsync(token);
                    try
                    {
                        waiting.Dispose();
                        using var saving = UploadMetrics.Measure(UploadMetrics.Save);
                        await save(new Core.Contracts.SaveFileRequest
                        {
                            Id = id, FolderId = folder, SessionId = session, Close = true,
                            Bytes = bytes, BufferCount = (int)length
                        }, token);
                        return new OkResult();
                    }
                    finally { gate.Release(); }
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
            catch (EndOfStreamException) { return new BadRequestResult(); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return new StatusCodeResult(408);
            }
            finally { _arrays.Release(); }
        }

        internal async Task<IActionResult> Receive(HttpRequest request, IFileStorageSettings settings,
            string storage, string folder, string id, Func<string, Action<long>, UploadHeader, CancellationToken, Task> publish)
        {
            var q = request.Query;
            string session = q["session"], hash = q["sha256"], previous = q["previous"].ToString();
            if (!Valid(storage) || storage.Equals(DirectoryName, StringComparison.OrdinalIgnoreCase) ||
                !Valid(id) || (folder != null && !Valid(folder)) ||
                session?.Length != 64 || !session.All(Uri.IsHexDigit) ||
                hash?.Length != 64 || !hash.All(Uri.IsHexDigit) ||
                !long.TryParse(q["offset"], out long offset) || offset < 0 ||
                !bool.TryParse(q["final"], out bool final) ||
                request.ContentLength is not long length || length <= 0 || length > 16 * MiB ||
                offset > long.MaxValue - length || (offset == 0 ? previous.Length != 0 : previous.Length != 64))
                return new BadRequestResult();

            if (!await EnsureInitialized(request, settings.RootDirectory))
                return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            string key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new[] { storage, folder, id, session })));
            Session state;
            lock (_sessions)
            {
                if (_disposed || _busy >= _limit) return new StatusCodeResult(429);
                if (!_sessions.TryGetValue(key, out state))
                {
                    if (offset != 0) return new ConflictResult();
                    if (_pending >= _pendingLimit || !MakeRoom()) return new StatusCodeResult(429);
                    _sessions.Add(key, state = new Session());
                    _pending++;
                }
                if (state.Busy) return new StatusCodeResult(429);
                if (state.CleanupPending && !TryRepair(key, state)) return new StatusCodeResult(503);
                state.Busy = true;
                _busy++;
            }

            string path = Path.Combine(_directory, key);
            string part = path + ".part";
            var token = request.HttpContext.RequestAborted;
            var saved = state.Saved;
            byte[] buffer = null;
            bool touched = false, archive = false, entered = false;
            string stage = "verify";
            try
            {
                if (state.Recovered)
                {
                    if (!await VerifyPrefix(part, saved, token))
                    {
                        state.Saved = null;
                        return new UnprocessableEntityResult();
                    }
                    state.Recovered = false;
                }

                if (offset < (saved?.Offset ?? 0))
                {
                    bool same = offset == 0
                        ? saved.FirstHash == hash && saved.FirstLength == length && saved.FirstFinal == final
                        : saved.LastStart == offset && saved.LastHash == hash && offset + length == saved.Offset && saved.Complete == final;
                    if (!same) return new ConflictResult();
                    if (!await CopyBlock(request.Body, null, length, hash, token)) return new UnprocessableEntityResult();
                    return Receipt(saved);
                }
                if (saved?.Complete == true || offset != (saved?.Offset ?? 0) || previous != (saved?.Chain ?? "") ||
                    (!final && saved != null && length != saved.FirstLength))
                    return new ConflictResult();

                Reserve(state, length);
                bool small = offset == 0 && final && length <= 65536;
                if (small)
                {
                    // Slow request bodies must not occupy a disk writer.
                    stage = "read";
                    buffer = ArrayPool<byte>.Shared.Rent((int)length);
                    if (!await ReadSmall(request.Body, buffer, (int)length, hash, token))
                        return new UnprocessableEntityResult();
                    await _smallWrites.WaitAsync(token);
                    entered = true;
                }
                var next = new Checkpoint(offset + length, offset, Chain(previous, hash), hash,
                    saved?.FirstHash ?? hash, saved?.FirstLength ?? (int)length, saved?.FirstFinal ?? final,
                    final, DateTime.UtcNow + _ttl);
                stage = "open";
                // Keep only the final writer through checkpoint and publication. On failure it
                // is disposed before Finish truncates the part to the last acknowledged offset.
                await using var writer = final && !small ? WindowsRename.TryOpenWriter(part, offset != 0) : null;
                var header = new UploadHeader { Writer = writer };
                await using (var fallback = writer == null ? await OpenPartAsync(part, offset, small, token) : null)
                {
                    var file = writer ?? fallback;
                    if (file.Length != offset) return new ConflictResult();
                    touched = true;
                    stage = "copy";
                    file.Position = offset;
                    if (small)
                    {
                        int size = (int)length;
                        header = new UploadHeader(size >= 8 ? BitConverter.ToUInt64(buffer, 0) : null,
                            Core.Helpers.FileSignatureDetector.PrefixExtension(buffer.AsSpan(0, size), true))
                        {
                            StagedBytes = buffer.AsMemory(0, size)
                        };
                        // Both writes must finish before publication or buffer reuse.
                        var write = file.WriteAsync(buffer.AsMemory(0, size), token);
                        try { await SaveSlot(key, state, next, token); }
                        finally { await write; }
                    }
                    else
                    {
                        using (UploadMetrics.Measure(UploadMetrics.BlockCopy))
                        {
                            if (!await CopyBlock(request.Body, file, length, hash, token)) return new UnprocessableEntityResult();
                        }
                        stage = "flush";
                        await FlushDataAsync(file, token);
                    }
                }

                stage = "checkpoint";
                if (!small) await CommitCheckpoint(key, path, state, next);
                if (final)
                {
                    stage = "publish";
                    var gate = PublicationGate(id);
                    await gate.WaitAsync(token);
                    try { await publish(part, size => { Reserve(state, size); archive = true; }, header, token); }
                    catch
                    {
                        if (!File.Exists(part)) state.Saved = next;
                        throw;
                    }
                    finally { gate.Release(); }
                }
                state.Saved = next;
                return Receipt(next);
            }
            // Windows can report access denied when replacing a locked .json.
            catch (Exception ex) when ((ex is IOException io && IsSharingViolation(io)) ||
                (stage == "checkpoint" && WindowsRename.Retry(ex, 0)))
            {
                if (request.HttpContext.RequestServices.GetService(typeof(ILogger<HttpUploadSessions>))
                    is ILogger<HttpUploadSessions> logger)
                    logger.LogWarning("HTTP upload file conflict at {Stage}, offset {Offset}, HRESULT {Code}, trace {Trace}",
                        stage, offset, ex.HResult, request.HttpContext.TraceIdentifier);
                // The client may retry this exact block. Never repeat the publication here.
                return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            }
            catch (QuotaExceeded) { return new StatusCodeResult(507); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return new StatusCodeResult(408);
            }
            finally
            {
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
                if (entered) _smallWrites.Release();
                Finish(key, state, saved, touched, archive);
            }
        }

        // Bound synchronous disk waits per storage root. Queued requests do not
        // occupy a worker, and cancellation before the flush rolls back the block.
        private readonly SemaphoreSlim _flushSlots = new(Limit("FlushParallel", 8, 512));

        private async ValueTask FlushDataAsync(FileStream file, CancellationToken token)
        {
            var waiting = UploadMetrics.Measure(UploadMetrics.FlushWait);
            await _flushSlots.WaitAsync(token);
            try
            {
                waiting.Dispose();
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                // Cancellation must not release the stream or the slot during a disk barrier.
                _disk.Enqueue(() =>
                {
                    try
                    {
                        if (token.IsCancellationRequested) { done.TrySetCanceled(token); return; }
                        using (UploadMetrics.Measure(UploadMetrics.Flush)) file.Flush(true);
                        done.SetResult(true);
                    }
                    catch (Exception ex) { done.TrySetException(ex); }
                });
                await done.Task.ConfigureAwait(false);
            }
            finally { _flushSlots.Release(); }
        }

        private static bool IsSharingViolation(IOException ex) =>
            ex.HResult == unchecked((int)0x80070020) || ex.HResult == unchecked((int)0x80070021);

        private static async ValueTask<FileStream> OpenPartAsync(string part, long offset, bool small, CancellationToken token)
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return new FileStream(part, offset == 0 ? FileMode.CreateNew : FileMode.Open,
                        FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous |
                        (small ? FileOptions.WriteThrough : FileOptions.SequentialScan));
                }
                catch (IOException ex) when (attempt < 5 && IsSharingViolation(ex))
                {
                    await Task.Delay(10 << attempt, token);
                }
            }
        }

        private static IActionResult Receipt(Checkpoint value) =>
            new OkObjectResult(new { offset = value.Offset, chain = value.Chain, complete = value.Complete });

        private static string Chain(string previous, string hash) =>
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(previous + hash)));

        private async ValueTask<bool> ReadSmall(Stream input, byte[] buffer, int length, string hash, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            int filled = 0;
            while (filled < length)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(_idle));
                using var reading = UploadMetrics.Measure(UploadMetrics.Read);
                int n = await input.ReadAsync(buffer.AsMemory(filled, length - filled), timeout.Token);
                if (n == 0) throw new EndOfStreamException();
                filled += n;
            }
            using var hashing = UploadMetrics.Measure(UploadMetrics.Hash);
            return Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, length))) == hash;
        }

        // Bound the extra working set even when the server accepts hundreds of
        // uploads. Slow request bodies cannot hold up unrelated sessions.
        private static readonly SemaphoreSlim LargeBuffers = new(8, 8);
        private const int ChunkSize = 128 * 1024;
        private static readonly ArrayPool<byte> BlockBuffers = ArrayPool<byte>.Create(2 * ChunkSize, 8);

        private async Task<bool> CopyBlock(Stream input, Stream output, long remaining, string expected, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            bool large = output != null && remaining > 65536 && LargeBuffers.Wait(0);
            var pool = large ? BlockBuffers : ArrayPool<byte>.Shared;
            ValueTask pending = default;
            int start = 0;
            byte[] buffer = null;
            try
            {
                int capacity = (int)Math.Min(remaining, large ? ChunkSize : 65536);
                buffer = pool.Rent(large ? 2 * capacity : capacity);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (remaining > 0)
                {
                    int count = (int)Math.Min(remaining, capacity);
                    var chunk = buffer.AsMemory(start, count);
                    for (int filled = 0; filled < count;)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(_idle));
                        int n = await input.ReadAsync(chunk.Slice(filled), timeout.Token);
                        if (n == 0) throw new EndOfStreamException();
                        filled += n;
                    }
                    sha.AppendData(chunk.Span);
                    remaining -= count;
                    // A corrupt final chunk must not reach the file or the flush queue.
                    if (remaining == 0 && Convert.ToHexString(sha.GetHashAndReset()) != expected) return false;
                    if (output != null)
                    {
                        // One outstanding write, never reuse its half until it completes.
                        var previous = pending;
                        pending = default;
                        await previous;
                        timeout.CancelAfter(TimeSpan.FromSeconds(_idle));
                        if (large && remaining != 0)
                        {
                            pending = WriteChunkAsync(output, chunk, timeout.Token);
                            start = capacity - start;
                        }
                        else await WriteChunkAsync(output, chunk, timeout.Token);
                    }
                }
                return true;
            }
            finally
            {
                try { await pending; }
                finally
                {
                    if (buffer != null) pool.Return(buffer);
                    if (large) LargeBuffers.Release();
                }
            }
        }

        private static async ValueTask WriteChunkAsync(Stream output, ReadOnlyMemory<byte> chunk, CancellationToken token)
        {
            using (UploadMetrics.Measure(UploadMetrics.BlockWrite))
                await output.WriteAsync(chunk, token);
        }
    }
}
