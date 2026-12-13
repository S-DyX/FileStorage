using Newtonsoft.Json;
using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
    internal static class HttpUpload
    {
        private const int BufferSize = 65536, MiB = 1024 * 1024;
        internal static readonly int ConnectSeconds = Setting("ConnectSeconds", 10, 86400);
        private static readonly int Idle = Setting("IdleSeconds", 60, 86400) * 1000;
        private static readonly int Ack = Setting("AckSeconds", 120, 86400) * 1000;
        private static readonly int Total = Setting("TotalSeconds", 0, 604800, 0);
        private static readonly int Retries = Setting("Retries", 3, 10, 0);
        private static readonly int Threshold = Setting("SingleMiB", 16, 16) * MiB;
        private static readonly int Block = Setting("BlockMiB", 8, 16) * MiB;
        private static readonly SemaphoreSlim Slots = new(Setting("Parallel", 16, 512));

        private static int Setting(string key, int fallback, int max, int min = 1) =>
            int.TryParse(Environment.GetEnvironmentVariable("FILESTORAGE_HttpUpload" + key), out var value)
                && value >= min && value <= max ? value : fallback;

        internal static async Task SaveAsync(IHttpClientFactory factory, string api, string storage,
            string id, string folder, Stream input, string sessionId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(input);
            if (!input.CanRead) throw new ArgumentException("Unreadable stream", nameof(input));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (Total > 0) timeout.CancelAfter(TimeSpan.FromSeconds(Total));
            var token = timeout.Token;
            try
            {
                await Slots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var client = factory == DefaultHttpClientFactory.Instance
                        ? DefaultHttpClientFactory.UploadClient : factory.CreateClient();
                    var session = string.IsNullOrEmpty(sessionId) ? Guid.NewGuid().ToString("N") : sessionId;
                    string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session)));
                    var url = RestHelper.WithName($"{api}upload-block?id={RestHelper.Encode(id)}&session={key}", storage);
                    if (folder != null) url += "&folderId=" + RestHelper.Encode(folder);
                    var request = new SaveBytesRequest { Id = id, FolderId = folder, SessionId = session };
                    await Transfer(client, input, url, RestHelper.WithName(api + "savebytes", storage), request, token)
                        .ConfigureAwait(false);
                }
                finally { Slots.Release(); }
            }
            catch (OperationCanceledException ex) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Total upload timeout expired", ex);
            }
        }

        private sealed class Receipt
        {
            public long Offset { get; set; }
            public string Chain { get; set; }
            public bool Complete { get; set; }
        }

        private static async Task Transfer(HttpClient client, Stream input, string url, string legacyUrl,
            SaveBytesRequest request, CancellationToken token)
        {
            long length = input.CanSeek ? input.Length - input.Position : -1;
            if (input.CanSeek && length < 0) throw new IOException("Stream position is past the end");
            if (length == 0) return; // Existing Stream overloads ignore empty input.
            int limit = length > 0 && length <= Threshold ? (int)length : Block;
            await using var spool = input.CanSeek ? null : new FileStream(
                Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            var source = spool ?? input;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int carry = -1;
                long offset = 0;
                string chain = "";
                bool legacy = false;
                Receipt receipt = null;
                while (true)
                {
                    if (spool != null)
                    {
                        spool.SetLength(0);
                        spool.Position = 0;
                    }
                    long start = source.Position;
                    int count = 0;
                    int target = length < 0 ? limit : (int)Math.Min(limit, length - offset);
                    while (count < target)
                    {
                        idle.CancelAfter(Idle);
                        int n;
                        if (carry >= 0)
                        {
                            buffer[0] = (byte)carry;
                            carry = -1;
                            n = 1;
                        }
                        else n = await input.ReadAsync(buffer.AsMemory(0, Math.Min(target - count, BufferSize)), idle.Token)
                            .ConfigureAwait(false);
                        if (n == 0) break;
                        sha.AppendData(buffer, 0, n);
                        if (spool != null) await spool.WriteAsync(buffer.AsMemory(0, n), idle.Token).ConfigureAwait(false);
                        count += n;
                    }
                    if (length >= 0 && count != target) throw new EndOfStreamException();
                    if (count == 0) return;
                    if (length < 0 && count == limit)
                    {
                        idle.CancelAfter(Idle);
                        if (await input.ReadAsync(buffer.AsMemory(0, 1), idle.Token).ConfigureAwait(false) != 0)
                            carry = buffer[0];
                    }
                    idle.CancelAfter(Timeout.Infinite);
                    bool final = length < 0 ? carry < 0 : offset + count == length;
                    string hash = Convert.ToHexString(sha.GetHashAndReset());
                    string next = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(chain + hash)));

                    // A replay of the first block may acknowledge an entire prefix. Validate it
                    // against the caller's input before sending any bytes past that prefix.
                    if (!legacy && (receipt == null || receipt.Offset == offset))
                    {
                        var address = $"{url}&offset={offset}&final={final}&sha256={hash}&previous={chain}";
                        receipt = await Send(client, address, source, start, count, offset == 0, token).ConfigureAwait(false);
                        legacy = receipt == null;
                    }
                    if (legacy)
                    {
                        source.Position = start;
                        await Legacy(client, legacyUrl, source, count, final, request, token).ConfigureAwait(false);
                    }
                    else if (receipt.Offset < offset + count ||
                        (receipt.Offset == offset + count && (receipt.Chain != next || receipt.Complete != final)) ||
                        (receipt.Offset > offset + count && final))
                        throw new InvalidDataException("HTTP upload prefix does not match the supplied file");

                    source.Position = start + count;
                    if (final) return;
                    offset += count;
                    chain = next;
                }
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Upload source stalled", ex);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        private static async Task<Receipt> Send(HttpClient client, string url, Stream input, long start, int count,
            bool first, CancellationToken token)
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                input.Position = start;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(Idle);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new BlockContent(input, count, deadline)
                    };
                    request.Headers.ExpectContinue = true;
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        deadline.Token).ConfigureAwait(false);
                    if (first && attempt == 0 && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                        return null;
                    response.EnsureSuccessStatusCode();
                    await response.Content.LoadIntoBufferAsync(4096).WaitAsync(deadline.Token).ConfigureAwait(false);
                    string json = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
                    return JsonConvert.DeserializeObject<Receipt>(json) ?? throw new InvalidDataException("Missing receipt");
                }
                catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
                {
                    if (attempt >= Retries) throw new TimeoutException("Upload or acknowledgement timed out", ex);
                }
                catch (HttpRequestException ex) when (attempt < Retries &&
                    ex.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    // Same session, offset and hash. Never retry a legacy append.
                }
                await Task.Delay(200 << attempt, token).ConfigureAwait(false);
            }
        }

        private sealed class BlockContent : HttpContent
        {
            private readonly Stream _input;
            private readonly int _count;
            private readonly CancellationTokenSource _deadline;

            internal BlockContent(Stream input, int count, CancellationTokenSource deadline)
            {
                _input = input;
                _count = count;
                _deadline = deadline;
                Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            }

            protected override bool TryComputeLength(out long length)
            {
                length = _count;
                return true;
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
                SerializeToStreamAsync(stream, context, _deadline.Token);

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken token)
            {
                var bytes = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    for (int remaining = _count; remaining > 0;)
                    {
                        _deadline.CancelAfter(Idle);
                        int n = await _input.ReadAsync(bytes.AsMemory(0, Math.Min(remaining, BufferSize)), token).ConfigureAwait(false);
                        if (n == 0) throw new EndOfStreamException();
                        await stream.WriteAsync(bytes.AsMemory(0, n), token).ConfigureAwait(false);
                        remaining -= n;
                    }
                    _deadline.CancelAfter(Ack);
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
        }

        private static async Task Legacy(HttpClient client, string url, Stream source, int count,
            bool final, SaveBytesRequest request, CancellationToken token)
        {
            var bytes = new byte[Math.Min(count, BufferSize)];
            while (count > 0)
            {
                if (count < bytes.Length) bytes = new byte[count];
                int filled = 0;
                while (filled < bytes.Length)
                {
                    int n = await source.ReadAsync(bytes.AsMemory(filled), token).ConfigureAwait(false);
                    if (n == 0) throw new EndOfStreamException();
                    filled += n;
                }
                count -= filled;
                request.Bytes = bytes;
                request.Close = final && count == 0;
                using var content = new ByteArrayContent(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(Ack);
                try
                {
                    using var response = await client.PostAsync(url, content, deadline.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                }
                catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("Legacy upload timed out", ex);
                }
            }
        }
    }
}
