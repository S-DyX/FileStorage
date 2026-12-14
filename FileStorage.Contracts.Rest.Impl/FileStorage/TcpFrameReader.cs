using Newtonsoft.Json;
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	// Читаем ровно один кадр. Следующий ответ остаётся в сокете даже при склейке пакетов.
	internal sealed class TcpFrameReader : IDisposable
	{
		private const int MaxFrameSize = 512 * 1024 * 1024;
		private const int Block = 64 * 1024;
		private const int Decoded = Block / 4 * 3;
		private readonly Socket _socket;
		private readonly long _deadline;
		private readonly CancellationToken? _asyncToken;
		private byte[] _buffer;
		internal bool InFrame { get; private set; }

		internal TcpFrameReader(Socket socket, int timeout)
		{
			_socket = socket;
			_deadline = Environment.TickCount64 + timeout;
		}

		internal TcpFrameReader(Socket socket, CancellationToken token)
		{
			_socket = socket;
			_asyncToken = token;
		}

		public void Dispose()
		{
			if (_buffer != null) ArrayPool<byte>.Shared.Return(_buffer);
			_buffer = null;
		}

		private async ValueTask Fill(Memory<byte> destination)
		{
			while (!destination.IsEmpty)
			{
				int n;
				if (_asyncToken is CancellationToken token)
					n = await _socket.ReceiveAsync(destination, SocketFlags.None, token).ConfigureAwait(false);
				else
				{
					long remaining = _deadline - Environment.TickCount64;
					if (remaining <= 0 || !_socket.Poll((int)Math.Min(int.MaxValue, remaining * 1000), SelectMode.SelectRead))
						throw new TimeoutException();
					n = _socket.Receive(destination.Span, SocketFlags.None);
				}
				if (n == 0)
					throw new EndOfStreamException("TCP connection closed");
				if (!InFrame && destination.Span[..n].IndexOf((byte)'@') >= 0)
					InFrame = true;
				destination = destination.Slice(n);
			}
		}

		internal TcpCommonMessage Read(TcpReadBuffer destination)
		{
			// Синхронный путь использует только Socket.Receive.
			if (_asyncToken.HasValue) throw new InvalidOperationException();
			return ReadAsync(destination).GetAwaiter().GetResult();
		}

		internal async ValueTask<TcpCommonMessage> ReadAsync(TcpReadBuffer destination)
		{
			Memory<byte> header = new byte[5];
			int have = 0;
			while (true)
			{
				// Первые пять байтов целиком, не захватывая следующий кадр.
				await Fill(header[have..]).ConfigureAwait(false);
				int size = BitConverter.ToInt32(header.Span[1..]);
				if (header.Span[0] != '@' || size < 0 || size > MaxFrameSize)
				{
					int next = header.Span.Slice(1).IndexOf((byte)'@') + 1;
					have = next == 0 ? 0 : header.Length - next;
					header.Slice(next, have).CopyTo(header);
					continue;
				}

				int n = Math.Min(size, Block);
				// Короткий ответ Write или GetSize читаем вместе с завершающим '#'.
				int take = size < 4096 ? n + 1 : n;
				if (_buffer == null || _buffer.Length < take)
				{
					Dispose();
					_buffer = ArrayPool<byte>.Shared.Rent(take);
				}
				await Fill(_buffer.AsMemory(0, take)).ConfigureAwait(false);
				if (take > n)
				{
					InFrame = false;
					return _buffer[n] == '#' ? Deserialize(_buffer, n) : null;
				}
				// Даже один неполный блок может развернуться в большую строку UTF-16.
				bool streamContent = size > Block || (destination != null && size >= 4096);
				var message = streamContent ? await ReadContent(n, size - n, destination).ConfigureAwait(false) : null;
				await Fill(header.Slice(0, 1)).ConfigureAwait(false);
				InFrame = false;
				if (header.Span[0] != '#')
					return null;
				return streamContent ? message : DeserializeRange(_buffer, n);
			}
		}

		private static TcpCommonMessage Deserialize(byte[] bytes, int length) =>
			TcpJson.Deserialize<TcpCommonMessage>(Encoding.UTF8.GetString(bytes, 0, length));

		// A complete range fits in the receive buffer. Decode its Base64 directly
		// into the caller's array and pass only the metadata through UTF-16.
		private static TcpCommonMessage DeserializeRange(byte[] buffer, int length)
		{
			if (JsonConvert.DefaultSettings != null) return Deserialize(buffer, length);
			var frame = buffer.AsSpan(0, length);
			int start = FindContent(frame);
			if (start < 0) return Deserialize(buffer, length);
			int count = frame[start..].IndexOf((byte)'"');
			if (count < 4 || count % 4 != 0) return Deserialize(buffer, length);
			var encoded = frame.Slice(start, count);
			var suffix = Encoding.UTF8.GetString(frame[(start + count)..]);
			// Leave escaped content and repeated properties to Json.NET.
			if (encoded.IndexOf((byte)'\\') >= 0 || suffix.Contains('\\') ||
				suffix.Contains("Content", StringComparison.OrdinalIgnoreCase) ||
				suffix.Contains("ReadCommand", StringComparison.OrdinalIgnoreCase)) return Deserialize(buffer, length);

			int padding = encoded[^1] != '=' ? 0 : encoded[^2] == '=' ? 2 : 1;
			var result = new byte[count / 4 * 3 - padding];
			if (Base64.DecodeFromUtf8(encoded, result, out int used, out int written) != OperationStatus.Done ||
				used != count || written != result.Length) return Deserialize(buffer, length);
			var message = TcpJson.Deserialize<TcpCommonMessage>(Encoding.UTF8.GetString(frame[..start]) + suffix);
			if (message?.ReadCommand == null) throw new InvalidDataException("Missing ReadCommand");
			message.ReadCommand.Content = result;
			return message;
		}

		// Только значение ReadCommand.Content. Строки с экранированными кавычками
		// и одноимённые поля других объектов не влияют на поиск.
		private static int FindContent(ReadOnlySpan<byte> prefix)
		{
			var reader = new Utf8JsonReader(prefix, false, default);
			bool readCommand = false;
			try
			{
				while (reader.Read())
				{
					if (reader.TokenType != JsonTokenType.PropertyName)
						continue;
					if (reader.CurrentDepth == 1)
						readCommand = reader.ValueTextEquals("ReadCommand");
					if (!readCommand || reader.CurrentDepth != 2 || !reader.ValueTextEquals("Content"))
						continue;
					int start = (int)reader.BytesConsumed;
					while (start < prefix.Length && prefix[start] is 9 or 10 or 13 or 32)
						start++;
					return start < prefix.Length && prefix[start] == '"' ? start + 1 : -1;
				}
			}
			catch (System.Text.Json.JsonException) { /* Остальные варианты разбирает Json.NET. */ }
			return -1;
		}

		private async ValueTask<TcpCommonMessage> ReadContent(int prefix, int remaining, TcpReadBuffer destination)
		{
			using var metadata = new MemoryStream();
			int start = FindContent(_buffer.AsSpan(0, prefix));
			if (start < 0)
				return await ReadRest(metadata, prefix, remaining).ConfigureAwait(false);

			// В малом кадре сохраняем прежний разбор нестандартного Base64 через Json.NET.
			if (remaining == 0)
			{
				var tail = _buffer.AsSpan(start, prefix - start);
				int end = tail.IndexOf((byte)'"');
				if (end < 0 || tail[..end].IndexOfAny((byte)' ', (byte)'\\') >= 0)
					return Deserialize(_buffer, prefix);
			}
			metadata.Write(_buffer, 0, start);
			int buffered = prefix - start;
			Buffer.BlockCopy(_buffer, start, _buffer, 0, buffered);
			var blocks = new List<byte[]>();
			var quote = new byte[1];
			try
			{
				while (true)
				{
					int take = Math.Min(Block - buffered, remaining);
					await Fill(_buffer.AsMemory(buffered, take)).ConfigureAwait(false);
					remaining -= take;
					buffered += take;
					var span = _buffer.AsMemory(0, buffered);
					int end = span.Span.IndexOf((byte)'"');
					var encoded = end < 0 ? span : span.Slice(0, end);
					if (end < 0 && remaining == 0)
						throw new InvalidDataException("Unterminated TCP content");

					// Неканонический JSON (например, экранированные слеши) оставляем
					// штатному десериализатору. Полные блоки не содержат padding.
					if (end < 0 && encoded.Span[^1] == '=' && encoded.Span.IndexOf((byte)'\\') < 0)
					{
						await Fill(quote).ConfigureAwait(false);
						remaining--;
						if (quote[0] != '"')
							throw new InvalidDataException("Invalid TCP padding");
						end = buffered;
						metadata.WriteByte(quote[0]);
					}
					if (encoded.Span.IndexOf((byte)'\\') >= 0 || (end < 0 && encoded.Span.IndexOf((byte)'=') >= 0))
					{
						foreach (var block in blocks)
						{
							Base64.EncodeToUtf8InPlace(block, Decoded, out int written);
							metadata.Write(block, 0, written);
						}
						return await ReadRest(metadata, buffered, remaining).ConfigureAwait(false);
					}

					if (end >= 0)
					{
						metadata.Write(_buffer, end, buffered - end);
						if (Base64.DecodeFromUtf8InPlace(span.Span.Slice(0, end), out int tail) != OperationStatus.Done)
							throw new InvalidDataException("Invalid TCP Base64");
						if (destination != null)
						{
							// Передаём владение блоками до проверки завершающего символа,
							// RequestId и статуса. В пользовательский Stream пока не пишем.
							destination.Take(blocks, Decoded, _buffer, tail);
							blocks = null;
							return await ReadRest(metadata, 0, remaining).ConfigureAwait(false);
						}
						int total = blocks.Count * Decoded;
						var result = new byte[total + tail];
						Buffer.BlockCopy(_buffer, 0, result, total, tail);
						var message = await ReadRest(metadata, 0, remaining).ConfigureAwait(false);
						for (int i = 0; i < blocks.Count; i++)
							Buffer.BlockCopy(blocks[i], 0, result, i * Decoded, Decoded);
						if (message?.ReadCommand == null)
							throw new InvalidDataException("Missing ReadCommand");
						message.ReadCommand.Content = result;
						return message;
					}

					var decoded = ArrayPool<byte>.Shared.Rent(Block);
					blocks.Add(decoded);
					Decode(encoded.Span, decoded.AsSpan(0, Decoded));
					buffered = 0;
				}
			}
			finally
			{
				if (blocks != null)
					foreach (var block in blocks)
						ArrayPool<byte>.Shared.Return(block);
			}
		}

		private static void Decode(ReadOnlySpan<byte> encoded, Span<byte> output)
		{
			if (Base64.DecodeFromUtf8(encoded, output, out int used, out int written) != OperationStatus.Done ||
				used != encoded.Length || written != output.Length)
				throw new InvalidDataException("Invalid TCP Base64");
		}

		private async ValueTask<TcpCommonMessage> ReadRest(MemoryStream metadata, int buffered, int remaining)
		{
			metadata.Write(_buffer, 0, buffered);
			while (remaining > 0)
			{
				int take = Math.Min(remaining, Block);
				await Fill(_buffer.AsMemory(0, take)).ConfigureAwait(false);
				metadata.Write(_buffer, 0, take);
				remaining -= take;
			}
			return Deserialize(metadata.GetBuffer(), (int)metadata.Length);
		}
	}
}
