using FileStorage.Core.Interfaces.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
            public Checkpoint Saved;
        }

        private sealed class QuotaExceeded : Exception { }
        private readonly Dictionary<string, Session> _sessions = new();
        private readonly Timer _sweep;
        private int _busy, _pending;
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
            var period = TimeSpan.FromSeconds(Math.Min(60, _ttl.TotalSeconds));
            _sweep = new Timer(_ => Sweep(), null, period, period);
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

        internal async Task<IActionResult> Receive(HttpRequest request, IFileStorageSettings settings,
            string storage, string folder, string id, Func<string, Action<long>, CancellationToken, Task> publish)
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

            Initialize(settings.RootDirectory);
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
                if (state.Busy || state.CleanupPending) return new StatusCodeResult(429);
                state.Busy = true;
                _busy++;
            }

            string path = Path.Combine(_directory, key);
            string part = path + ".part";
            var token = request.HttpContext.RequestAborted;
            var saved = state.Saved;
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
                    if (await CopyBlock(request.Body, null, length, token) != hash) return new UnprocessableEntityResult();
                    return Receipt(saved);
                }
                if (saved?.Complete == true || offset != (saved?.Offset ?? 0) || previous != (saved?.Chain ?? "") ||
                    (!final && saved != null && length != saved.FirstLength))
                    return new ConflictResult();

                Reserve(state, length);
                await using (var file = new FileStream(part, offset == 0 ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    if (file.Length != offset) return new ConflictResult();
                    file.Position = offset;
                    if (await CopyBlock(request.Body, file, length, token) != hash) return new UnprocessableEntityResult();
                    file.Flush(true);
                }

                var next = new Checkpoint(offset + length, offset, Chain(previous, hash), hash,
                    saved?.FirstHash ?? hash, saved?.FirstLength ?? (int)length, saved?.FirstFinal ?? final,
                    final, DateTime.UtcNow + _ttl);
                // Install the intent before publication. MoveFile consumes .part on success.
                Save(path, next);
                if (final)
                {
                    try { await publish(part, size => Reserve(state, size), token); }
                    finally
                    {
                        if (!File.Exists(part)) state.Saved = next;
                    }
                }
                state.Saved = next;
                return Receipt(next);
            }
            catch (QuotaExceeded) { return new StatusCodeResult(507); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return new StatusCodeResult(408);
            }
            finally
            {
                Finish(key, state, saved);
            }
        }

        private static IActionResult Receipt(Checkpoint value) =>
            new OkObjectResult(new { offset = value.Offset, chain = value.Chain, complete = value.Complete });

        private static string Chain(string previous, string hash) =>
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(previous + hash)));

        private async Task<string> CopyBlock(Stream input, Stream output, long remaining, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (remaining > 0)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(_idle));
                    int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, 65536)), timeout.Token);
                    if (count == 0) throw new EndOfStreamException();
                    sha.AppendData(buffer, 0, count);
                    if (output != null) await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                    remaining -= count;
                }
                return Convert.ToHexString(sha.GetHashAndReset());
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}
