using System;
using System.IO;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Service.Registry.Utils;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	/// <summary>
	/// Общие операции REST-клиентов: кодирование параметров запроса, GET/POST с проверкой ответа
	/// </summary>
	internal static class RestHelper
	{
		/// <summary>
		/// Значение параметра запроса в URL-кодировке (раньше id и имена подставлялись как есть,
		/// и символы вроде '&amp;', '#', '+' или пробела ломали запрос)
		/// </summary>
		public static string Encode(string value)
		{
			return Uri.EscapeDataString(value ?? string.Empty);
		}

		/// <summary>
		/// Добавляет к адресу имя хранилища, если оно задано
		/// </summary>
		public static string WithName(string address, string storageName)
		{
			if (string.IsNullOrEmpty(storageName))
				return address;
			return address + (address.Contains("?") ? "&" : "?") + "name=" + Encode(storageName);
		}

		public static string GetString(HttpClient client, string url)
		{
			return RunSyncUtil.RunSync(() => client.GetStringAsync(url));
		}

		/// <summary>
		/// GET без разбора тела ответа; true, если сервер ответил успешно
		/// </summary>
		public static bool GetOk(HttpClient client, string url)
		{
			using (var response = RunSyncUtil.RunSync(() => client.GetAsync(url)))
			{
				return response.IsSuccessStatusCode;
			}
		}

		/// <summary>
		/// GET без разбора тела ответа; исключение, если сервер ответил ошибкой
		/// </summary>
		public static void GetEnsureSuccess(HttpClient client, string url)
		{
			using (var response = RunSyncUtil.RunSync(() => client.GetAsync(url)))
			{
				response.EnsureSuccessStatusCode();
			}
		}

		/// <summary>
		/// Строка из ответа: ASP.NET Core отдаёт строку как text/plain, а при JSON-форматере — в кавычках
		/// </summary>
		public static string ParseString(string response)
		{
			if (string.IsNullOrEmpty(response))
				return null;
			return response.StartsWith("\"") ? JsonConvert.DeserializeObject<string>(response) : response;
		}

		/// <summary>
		/// POST произвольного содержимого; исключение, если сервер ответил ошибкой. Возвращает тело ответа.
		/// </summary>
		public static string PostContent(HttpClient client, string url, HttpContent content)
		{
			using (var response = RunSyncUtil.RunSync(() => client.PostAsync(url, content)))
			{
				response.EnsureSuccessStatusCode();
				return RunSyncUtil.RunSync(() => response.Content.ReadAsStringAsync());
			}
		}

		// A byte[] can close a legacy append session. Never replay an ambiguous write.
		internal static void SaveArray(HttpClient client, string api, string storage, SaveBytesRequest data)
		{
			RunSyncUtil.RunSync(async () =>
			{
				using var deadline = new CancellationTokenSource(client.Timeout);
				var token = deadline.Token;
				if (data.Bytes is { Length: > 0 } && data.Close)
				{
					bool large = data.Bytes.Length > 16 * 1024 * 1024;
					var route = large ? "save-binary-large" : "save-binary";
					var url = WithName($"{api}{route}?id={Encode(data.Id)}", storage);
					if (data.FolderId != null) url += "&folderId=" + Encode(data.FolderId);
					using var message = new HttpRequestMessage(HttpMethod.Post, url);
					if (large) message.Headers.ExpectContinue = true;
					message.Content = new ByteArrayContent(data.Bytes);
					message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
					message.Headers.Add("X-File-SHA256", Convert.ToHexString(SHA256.HashData(data.Bytes)));
					if (!string.IsNullOrEmpty(data.SessionId))
						message.Headers.Add("X-File-Session", Encode(data.SessionId));
					using var response = await client.SendAsync(message, token).ConfigureAwait(false);
					if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
					{
						response.EnsureSuccessStatusCode();
						return;
					}
				}

				using var content = new ByteArrayContent(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(data));
				content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
				using var legacy = await client.PostAsync(WithName(api + "savebytes", storage), content, token)
					.ConfigureAwait(false);
				legacy.EnsureSuccessStatusCode();
			});
		}

		// Keep the timeout active while consuming the body after ResponseHeadersRead.
		internal static async Task DownloadAsync(HttpClient client, string api, string query, string storageName,
			Stream output, CancellationToken token)
		{
			ArgumentNullException.ThrowIfNull(output);
			string Url(string method) => WithName($"{api}{method}?{query}", storageName);
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
			timeout.CancelAfter(client.Timeout);
			var ct = timeout.Token;
			using (var response = await client.GetAsync(Url("stream"), HttpCompletionOption.ResponseHeadersRead, ct)
				.ConfigureAwait(false))
			{
				if (response.StatusCode == HttpStatusCode.NoContent) return;
				if (response.StatusCode != HttpStatusCode.NotFound && response.StatusCode != HttpStatusCode.MethodNotAllowed)
				{
					response.EnsureSuccessStatusCode();
					await response.Content.CopyToAsync(output, ct).ConfigureAwait(false);
					return;
				}
			}

			// Older servers may only expose size/getbytes. Never retry after writing any data.
			using var sizeResponse = await client.GetAsync(Url("size"), ct).ConfigureAwait(false);
			if (sizeResponse.StatusCode == HttpStatusCode.NotFound) return;
			sizeResponse.EnsureSuccessStatusCode();
			var json = await sizeResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
			long length = JsonConvert.DeserializeAnonymousType(json, new { Size = 0L })?.Size ?? 0;
			for (long offset = 0; offset < length;)
			{
				long count = Math.Min(100000, length - offset);
				var url = $"{Url("getbytes")}&offset={offset}&count={count}";
				var bytes = await HttpRangeReader.ReadLegacyAsync(client, url, offset, count, ct).ConfigureAwait(false);
				if (bytes == null || bytes.Length == 0)
					throw new InvalidDataException("Invalid getbytes response");
				await output.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
				offset += bytes.Length;
			}
		}

		/// <summary>
		/// Открывает тело ответа как поток, не загружая его в память. null — файла нет (404 или пустой ответ).
		/// </summary>
		public static Stream OpenRead(HttpClient client, string url)
		{
			return RunSyncUtil.RunSync(() => OpenReadAsync(client, url, CancellationToken.None));
		}

		internal static async Task<Stream> OpenReadAsync(HttpClient client, string url, CancellationToken token)
		{
			var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
			if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.NoContent)
			{
				response.Dispose();
				return null;
			}
			try
			{
				response.EnsureSuccessStatusCode();
				var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
				return new HttpResponseStream(response, stream);
			}
			catch
			{
				response.Dispose();
				throw;
			}
		}
	}

	/// <summary>
	/// Содержимое запроса из потока вызывающего кода: копирует поток, но не закрывает его
	/// (StreamContent закрывает поток вместе с собой)
	/// </summary>
	internal sealed class NonDisposingStreamContent : HttpContent
	{
		private const int BufferSize = 64 * 1024;

		private readonly Stream _stream;

		public NonDisposingStreamContent(Stream stream)
		{
			_stream = stream ?? throw new ArgumentNullException(nameof(stream));
		}

		protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
		{
			return _stream.CopyToAsync(stream, BufferSize);
		}

		protected override Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken cancellationToken)
		{
			return _stream.CopyToAsync(stream, BufferSize, cancellationToken);
		}

		protected override bool TryComputeLength(out long length)
		{
			if (_stream.CanSeek)
			{
				length = _stream.Length - _stream.Position;
				return true;
			}
			length = 0;
			return false;
		}
	}

	/// <summary>
	/// Поток тела HTTP-ответа; при закрытии освобождает и сам ответ
	/// </summary>
	internal sealed class HttpResponseStream : Stream
	{
		private readonly HttpResponseMessage _response;
		private readonly Stream _stream;

		public HttpResponseStream(HttpResponseMessage response, Stream stream)
		{
			_response = response;
			_stream = stream;
		}

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => _response.Content.Headers.ContentLength ?? throw new NotSupportedException();
		public override long Position
		{
			get => throw new NotSupportedException();
			set => throw new NotSupportedException();
		}

		public override int Read(byte[] buffer, int offset, int count)
		{
			return _stream.Read(buffer, offset, count);
		}

		public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
			_stream.ReadAsync(buffer, offset, count, cancellationToken);

		public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
			_stream.ReadAsync(buffer, cancellationToken);

		public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
			_stream.CopyToAsync(destination, bufferSize, cancellationToken);

		public override void Flush()
		{
		}

		public override long Seek(long offset, SeekOrigin origin)
		{
			throw new NotSupportedException();
		}

		public override void SetLength(long value)
		{
			throw new NotSupportedException();
		}

		public override void Write(byte[] buffer, int offset, int count)
		{
			throw new NotSupportedException();
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_stream.Dispose();
				_response.Dispose();
			}
			base.Dispose(disposing);
		}
	}
}
