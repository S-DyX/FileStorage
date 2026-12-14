using FileStorage.Core.Helpers;
using FileStorage.Core.Interfaces.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    public sealed partial class HttpUploadSessions
    {
        private async Task<IActionResult> StageArray(HttpRequest request, IFileStorageSettings settings,
            string id, string session, string hash, long length,
            Func<string, string, Action<long>, UploadHeader, CancellationToken, Task> publish, CancellationToken token)
        {
            if (!await EnsureInitialized(request, settings.RootDirectory))
                return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            // No resumable metadata. Recovery removes an orphaned part after a restart.
            string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            string part = Path.Combine(_directory, key + ".part");
            var state = new Session { Busy = true };
            lock (_sessions)
            {
                if (_disposed || _busy >= _limit || _pending >= _pendingLimit) return new StatusCodeResult(429);
                _sessions.Add(key, state);
                _pending++;
                _busy++;
            }
            bool touched = false;
            try
            {
                Reserve(state, length);
                UploadHeader? header;
                await using var writer = WindowsRename.TryOpenWriter(part);
                using (UploadMetrics.Measure(UploadMetrics.Stage))
                await using (var fallback = writer == null ? new FileStream(part, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan) : null)
                {
                    var output = writer ?? fallback;
                    touched = true;
                    header = await CopyArray(request.Body, output, length, hash, token);
                }
                if (!header.HasValue) return new UnprocessableEntityResult();

                var gate = PublicationGate(id);
                var waiting = UploadMetrics.Measure(UploadMetrics.Gate);
                await gate.WaitAsync(token);
                try
                {
                    waiting.Dispose();
                    using var publishing = UploadMetrics.Measure(UploadMetrics.Publish);
                    bool archive = false;
                    await publish(part, session, bytes => { Reserve(state, bytes); archive = true; }, header.Value with { Writer = writer }, token);
                    touched = archive;
                    return new OkResult();
                }
                finally { gate.Release(); }
            }
            catch (QuotaExceeded) { return new StatusCodeResult(507); }
            finally { Finish(key, state, null, touched, false); }
        }

        private async Task<UploadHeader?> CopyArray(Stream body, FileStream output, long remaining,
            string hash, CancellationToken token)
        {
            const int block = 256 * 1024;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(2 * block);
            ValueTask pending = default;
            int start = 0;
            UploadHeader? header = null;
            try
            {
                while (remaining > 0)
                {
                    int count = (int)Math.Min(block, remaining);
                    var chunk = buffer.AsMemory(start, count);
                    for (int filled = 0; filled < count;)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(_idle));
                        using var reading = UploadMetrics.Measure(UploadMetrics.Read);
                        int n = await body.ReadAsync(chunk.Slice(filled), timeout.Token);
                        if (n == 0) throw new EndOfStreamException();
                        filled += n;
                    }
                    header ??= new UploadHeader(BitConverter.ToUInt64(chunk.Span),
                        Core.Helpers.FileSignatureDetector.PrefixExtension(chunk.Span, false));
                    using (UploadMetrics.Measure(UploadMetrics.Hash)) sha.AppendData(chunk.Span);
                    // Alternate halves so hashing and reading overlap the previous write.
                    var previous = pending;
                    pending = default;
                    using var writing = UploadMetrics.Measure(UploadMetrics.WriteWait);
                    await previous;
                    pending = output.WriteAsync(chunk, token);
                    remaining -= count;
                    start = block - start;
                }
                using var hashing = UploadMetrics.Measure(UploadMetrics.Hash);
                return Convert.ToHexString(sha.GetHashAndReset()) == hash ? header : null;
            }
            finally
            {
                try { using (UploadMetrics.Measure(UploadMetrics.WriteWait)) await pending; }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
        }
    }
}
