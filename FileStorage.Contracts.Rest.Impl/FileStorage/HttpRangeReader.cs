using Service.Registry.Utils;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	internal static class HttpRangeReader
	{
		private static readonly JsonSerializerOptions LegacyOptions = new() { PropertyNameCaseInsensitive = true };

		internal static byte[] Read(HttpClient client, string api, string query, string name, long offset, long count)
		{
			if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
			return RunSyncUtil.RunSync(() => ReadAsync(client, api, query, name, offset, count));
		}

		private static async Task<byte[]> ReadAsync(HttpClient client, string api, string query, string name, long offset, long count)
		{
			using var timeout = new CancellationTokenSource(client.Timeout);
			var token = timeout.Token;
			long last = offset + Math.Min(count - 1, long.MaxValue - offset);
			using var request = new HttpRequestMessage(HttpMethod.Get, RestHelper.WithName($"{api}stream?{query}", name));
			request.Headers.Range = new RangeHeaderValue(offset, last);
			request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
			request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));

			using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
			{
				switch (response.StatusCode)
				{
					case HttpStatusCode.PartialContent:
						return await ReadPartialAsync(response.Content, offset, last, token).ConfigureAwait(false);
					case HttpStatusCode.RequestedRangeNotSatisfiable:
						var range = response.Content.Headers.ContentRange;
						if (range != null && !range.HasRange && range.Length <= offset &&
							string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase))
							return Array.Empty<byte>();
						response.EnsureSuccessStatusCode();
						break;
					case HttpStatusCode.NoContent:
						return null;
					case HttpStatusCode.OK:
					case HttpStatusCode.NotFound:
					case HttpStatusCode.MethodNotAllowed:
						break;
					default:
						response.EnsureSuccessStatusCode();
						throw new InvalidDataException("Unexpected HTTP range response.");
				}
			}

			// Older servers can ignore Range or lack the stream route. Release the response before retrying.
			var url = RestHelper.WithName($"{api}getbytes?{query}&offset={offset}&count={count}", name);
			return await ReadLegacyAsync(client, url, offset, count, token).ConfigureAwait(false);
		}

		internal static async Task<byte[]> ReadLegacyAsync(HttpClient client, string url, long offset, long count, CancellationToken token)
		{
			using var legacy = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
			legacy.EnsureSuccessStatusCode();
			if (legacy.StatusCode == HttpStatusCode.NoContent) return null;
			using var body = await legacy.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
			var result = await JsonSerializer.DeserializeAsync<GetBytesResult>(body, LegacyOptions, token).ConfigureAwait(false);
			if ((result?.Offset != null && result.Offset != offset) || result?.Bytes?.LongLength > count)
				throw new InvalidDataException("Invalid getbytes response.");
			return result?.Bytes;
		}

		private static async Task<byte[]> ReadPartialAsync(HttpContent content, long offset, long last, CancellationToken token)
		{
			var headers = content.Headers;
			var range = headers.ContentRange;
			if (range == null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
				range.From != offset || range.To != Math.Min(last, range.Length - 1 ?? last) ||
				headers.ContentEncoding.Count != 0)
				throw new InvalidDataException("Unexpected HTTP Content-Range or encoding.");

			long length = range.To.Value - offset + 1;
			if (length > Array.MaxLength || (headers.ContentLength.HasValue && headers.ContentLength != length))
				throw new InvalidDataException("Invalid HTTP range length.");

			using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
			var bytes = new byte[(int)length];
			int position = 0;
			while (position < bytes.Length)
			{
				int read = await stream.ReadAsync(bytes.AsMemory(position), token).ConfigureAwait(false);
				if (read == 0) throw new EndOfStreamException();
				position += read;
			}
			if (!headers.ContentLength.HasValue && await stream.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
				throw new InvalidDataException("Excess HTTP range data.");
			return bytes;
		}
	}
}
