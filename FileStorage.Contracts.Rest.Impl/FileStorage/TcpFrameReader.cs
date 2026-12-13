using Newtonsoft.Json;
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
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
		private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(Block);
		internal bool InFrame { get; private set; }

		internal TcpFrameReader(Socket socket, int timeout)
		{
			_socket = socket;
			_deadline = Environment.TickCount64 + timeout;
		}

		public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);

		private void Fill(Span<byte> destination)
		{
			while (!destination.IsEmpty)
			{
				long remaining = _deadline - Environment.TickCount64;
				if (remaining <= 0 || !_socket.Poll((int)Math.Min(int.MaxValue, remaining * 1000), SelectMode.SelectRead))
					throw new TimeoutException();
				int n = _socket.Receive(destination, SocketFlags.None);
				if (n == 0)
					throw new EndOfStreamException("TCP connection closed");
				destination = destination.Slice(n);
			}
		}

		internal TcpCommonMessage Read(TcpReadBuffer destination)
		{
			Span<byte> header = stackalloc byte[5];
			int have = 0;
			while (true)
			{
				Fill(header.Slice(have, have == 0 ? 1 : header.Length - have));
				if (have == 0 && header[0] != '@')
					continue;
				InFrame = true;
				if (have == 0)
					Fill(header.Slice(1));
				int size = BitConverter.ToInt32(header.Slice(1));
				if (size < 0 || size > MaxFrameSize)
				{
					int next = header.Slice(1).IndexOf((byte)'@') + 1;
					have = next == 0 ? 0 : header.Length - next;
					header.Slice(next, have).CopyTo(header);
					continue;
				}

				int n = Math.Min(size, Block);
				Fill(_buffer.AsSpan(0, n));
				// Даже один неполный блок может развернуться в большую строку UTF-16.
				bool streamContent = size > Block || (destination != null && size >= 4096);
				var message = streamContent ? ReadContent(n, size - n, destination) : null;
				Fill(header.Slice(0, 1));
				InFrame = false;
				if (header[0] != '#')
					return null;
				return streamContent ? message : Deserialize(_buffer, n);
			}
		}

		private static TcpCommonMessage Deserialize(byte[] bytes, int length) =>
			JsonConvert.DeserializeObject<TcpCommonMessage>(Encoding.UTF8.GetString(bytes, 0, length));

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

		private TcpCommonMessage ReadContent(int prefix, int remaining, TcpReadBuffer destination)
		{
			using var metadata = new MemoryStream();
			int start = FindContent(_buffer.AsSpan(0, prefix));
			if (start < 0)
				return ReadRest(metadata, prefix, remaining);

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
			Span<byte> quote = stackalloc byte[1];
			try
			{
				while (true)
				{
					int take = Math.Min(Block - buffered, remaining);
					Fill(_buffer.AsSpan(buffered, take));
					remaining -= take;
					buffered += take;
					var span = _buffer.AsSpan(0, buffered);
					int end = span.IndexOf((byte)'"');
					var encoded = end < 0 ? span : span.Slice(0, end);
					if (end < 0 && remaining == 0)
						throw new InvalidDataException("Unterminated TCP content");

					// Неканонический JSON (например, экранированные слеши) оставляем
					// штатному десериализатору. Полные блоки не содержат padding.
					if (end < 0 && encoded[^1] == '=' && encoded.IndexOf((byte)'\\') < 0)
					{
						Fill(quote);
						remaining--;
						if (quote[0] != '"')
							throw new InvalidDataException("Invalid TCP padding");
						end = buffered;
						metadata.WriteByte(quote[0]);
					}
					if (encoded.IndexOf((byte)'\\') >= 0 || (end < 0 && encoded.IndexOf((byte)'=') >= 0))
					{
						foreach (var block in blocks)
						{
							Base64.EncodeToUtf8InPlace(block, Decoded, out int written);
							metadata.Write(block, 0, written);
						}
						return ReadRest(metadata, buffered, remaining);
					}

					if (end >= 0)
					{
						metadata.Write(_buffer, end, buffered - end);
						if (Base64.DecodeFromUtf8InPlace(span.Slice(0, end), out int tail) != OperationStatus.Done)
							throw new InvalidDataException("Invalid TCP Base64");
						if (destination != null)
						{
							// Передаём владение блоками до проверки завершающего символа,
							// RequestId и статуса. В пользовательский Stream пока не пишем.
							destination.Take(blocks, Decoded, _buffer, tail);
							blocks = null;
							return ReadRest(metadata, 0, remaining);
						}
						int total = blocks.Count * Decoded;
						var result = new byte[total + tail];
						Buffer.BlockCopy(_buffer, 0, result, total, tail);
						var message = ReadRest(metadata, 0, remaining);
						for (int i = 0; i < blocks.Count; i++)
							Buffer.BlockCopy(blocks[i], 0, result, i * Decoded, Decoded);
						if (message?.ReadCommand == null)
							throw new InvalidDataException("Missing ReadCommand");
						message.ReadCommand.Content = result;
						return message;
					}

					var decoded = ArrayPool<byte>.Shared.Rent(Block);
					blocks.Add(decoded);
					Decode(encoded, decoded.AsSpan(0, Decoded));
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

		private TcpCommonMessage ReadRest(MemoryStream metadata, int buffered, int remaining)
		{
			metadata.Write(_buffer, 0, buffered);
			while (remaining > 0)
			{
				int take = Math.Min(remaining, Block);
				Fill(_buffer.AsSpan(0, take));
				metadata.Write(_buffer, 0, take);
				remaining -= take;
			}
			return Deserialize(metadata.GetBuffer(), (int)metadata.Length);
		}
	}
}
