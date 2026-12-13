using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    /// <summary>Per-host registry of bounded, expiring HTTP upload sessions.</summary>
    public sealed class HttpUploadSessions : IDisposable
    {
        private const int MiB = 1024 * 1024;
        private sealed class Session
        {
            public FileStream File;
            public DateTime Expires;
            public bool Busy, Complete;
            public long Offset, LastStart;
            public string Chain = "", LastHash, FirstHash;
            public int FirstLength;
            public bool FirstFinal;
        }

        private readonly record struct Key(string Storage, string Folder, string Id, string SessionId);
        private readonly Dictionary<Key, Session> _sessions = new();
        private readonly Timer _sweep;
        private int _busy, _pending;
        private bool _disposed;
        private readonly int _limit = Limit("Parallel", 16, 512);
        private readonly int _pendingLimit = Limit("Sessions", 128, 4096);
        private readonly int _idle = Limit("IdleSeconds", 60, 86400);
        private readonly TimeSpan _ttl = TimeSpan.FromSeconds(Limit("SessionSeconds", 1800, 86400));

        private static int Limit(string key, int fallback, int max) =>
            int.TryParse(Environment.GetEnvironmentVariable("FILESTORAGE_HttpUpload" + key), out var value)
                && value > 0 && value <= max ? value : fallback;

        public HttpUploadSessions()
        {
            var period = TimeSpan.FromSeconds(Math.Min(60, _ttl.TotalSeconds));
            _sweep = new Timer(_ => Sweep(), null, period, period);
        }

        private void Sweep()
        {
            lock (_sessions)
            {
                var now = DateTime.UtcNow;
                foreach (var pair in _sessions.Where(p => !p.Value.Busy && (_disposed || p.Value.Expires <= now)).ToArray())
                    Remove(pair.Key, pair.Value);
            }
        }

        private void Remove(Key key, Session state)
        {
            _sessions.Remove(key);
            if (!state.Complete) _pending--;
            state.File?.Dispose();
        }

        public void Dispose()
        {
            _sweep.Dispose();
            lock (_sessions) _disposed = true;
            Sweep();
        }

        private static bool Valid(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 255 &&
            value != "." && value != ".." && value.IndexOfAny(new[] { '/', '\\', ':', '\0' }) < 0;

        internal async Task<IActionResult> Receive(HttpRequest request, string storage, string folder, string id,
            Func<Stream, CancellationToken, Task> publish)
        {
            var q = request.Query;
            string session = q["session"], hash = q["sha256"], previous = q["previous"].ToString();
            if (!Valid(storage) || !Valid(id) || (folder != null && !Valid(folder)) ||
                session?.Length != 64 || !session.All(Uri.IsHexDigit) ||
                hash?.Length != 64 || !hash.All(Uri.IsHexDigit) ||
                !long.TryParse(q["offset"], out long offset) || offset < 0 ||
                !bool.TryParse(q["final"], out bool final) ||
                request.ContentLength is not long length || length <= 0 || length > 16 * MiB ||
                offset > long.MaxValue - length || (offset == 0 ? previous.Length != 0 : previous.Length != 64))
                return new BadRequestResult();

            var key = new Key(storage, folder, id, session);
            Session state;
            lock (_sessions)
            {
                if (_disposed || _busy >= _limit) return new StatusCodeResult(429);
                if (!_sessions.TryGetValue(key, out state))
                {
                    if (offset != 0) return new ConflictResult();
                    if (_pending >= _pendingLimit) return new StatusCodeResult(429);
                    // Bound receipts as well as partial files. Never evict a live upload.
                    if (_sessions.Count >= _pendingLimit + 8192)
                    {
                        var oldest = _sessions.Where(x => !x.Value.Busy && x.Value.Complete)
                            .OrderBy(x => x.Value.Expires).Take(256).ToArray();
                        foreach (var pair in oldest) Remove(pair.Key, pair.Value);
                    }
                    _sessions.Add(key, state = new Session());
                    _pending++;
                }
                if (state.Busy) return new StatusCodeResult(429);
                state.Busy = true;
                _busy++;
            }

            try
            {
                bool replay = offset < state.Offset;
                if (replay)
                {
                    // A replay of block zero also discovers the last confirmed prefix.
                    bool same = offset == 0
                        ? state.FirstHash == hash && state.FirstLength == length && state.FirstFinal == final
                        : state.LastStart == offset && state.LastHash == hash && offset + length == state.Offset && state.Complete == final;
                    if (!same) return new ConflictResult();
                }
                else if (state.Complete || offset != state.Offset || previous != state.Chain)
                    return new ConflictResult();

                if (!replay)
                {
                    state.File ??= new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
                        FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                    state.File.Position = offset;
                }
                var token = request.HttpContext.RequestAborted;
                string actual = await CopyBlock(request.Body, replay ? null : state.File, length, token);
                if (actual != hash) return new UnprocessableEntityResult();
                if (!replay)
                {
                    if (final)
                    {
                        state.File.Position = 0;
                        await publish(state.File, token);
                    }
                    if (offset == 0)
                    {
                        state.FirstHash = hash;
                        state.FirstLength = (int)length;
                        state.FirstFinal = final;
                    }
                    state.LastHash = hash;
                    state.LastStart = offset;
                    state.Offset += length;
                    state.Chain = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(previous + hash)));
                    if (final)
                    {
                        lock (_sessions)
                        {
                            state.Complete = true;
                            _pending--;
                        }
                        var file = state.File;
                        state.File = null;
                        file.Dispose();
                    }
                }
                return new OkObjectResult(new { offset = state.Offset, chain = state.Chain, complete = state.Complete });
            }
            catch (OperationCanceledException) when (!request.HttpContext.RequestAborted.IsCancellationRequested)
            {
                return new StatusCodeResult(408);
            }
            finally
            {
                try
                {
                    // A disconnect or checksum failure must never advance the committed prefix.
                    if (state.File != null && state.File.Length != state.Offset)
                        state.File.SetLength(state.Offset);
                }
                finally
                {
                    lock (_sessions)
                    {
                        state.Expires = DateTime.UtcNow + _ttl;
                        state.Busy = false;
                        _busy--;
                        if (_disposed || state.Offset == 0) Remove(key, state);
                    }
                }
            }
        }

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
