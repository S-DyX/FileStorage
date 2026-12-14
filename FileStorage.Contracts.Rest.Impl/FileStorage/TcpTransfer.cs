using Newtonsoft.Json;
using System;
using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	internal static class TcpTransfer
	{
		internal const int ChunkSize = 256 * 1024;
		// Async sends can rent and return on different workers. Keep bounded caches
		// independent of ThreadPool size and never mix the source and frame pools.
		private static readonly ArrayPool<byte> Sources = ArrayPool<byte>.Create(ChunkSize, 16);
		private static readonly ArrayPool<byte> Frames = ArrayPool<byte>.Create(2 * ChunkSize, 16);
		private static readonly Encoding Utf8 = new UTF8Encoding(false);

		internal static void Upload(CommandTcpSocketClient client, string file, string folder,
			string storage, string session, byte[] bytes)
		{
			if (bytes == null || bytes.Length <= ChunkSize)
			{
				SendChunk(client, file, folder, storage, session, bytes, true);
				return;
			}
			using var input = new MemoryStream(bytes, writable: false);
			Upload(client, file, folder, storage, session, input);
		}

		internal static void Upload(CommandTcpSocketClient client, string file, string folder,
			string storage, string session, Stream input)
		{
			// Только обычный MemoryStream гарантирует точный остаток и отсутствие
			// дополнительных данных за объявленной длиной.
			if (input?.GetType() == typeof(MemoryStream))
			{
				long remaining = input.Length - input.Position;
				if (remaining <= ChunkSize)
				{
					int size = (int)Math.Max(0, remaining);
					var small = Sources.Rent(size);
					try
					{
						int read = input.Read(small, 0, size);
						SendChunk(client, file, folder, storage, session, small, true, read);
					}
					finally { Sources.Return(small); }
					return;
				}
			}
			var buffer = Sources.Rent(ChunkSize);
			try
			{
				int count = 0;
				var lookahead = new byte[1];
				while (true)
				{
					while (count < ChunkSize)
					{
						int n = input.Read(buffer, count, ChunkSize - count);
						if (n == 0)
							break;
						count += n;
					}
					// Один байт опережения определяет IsClose без второго полного блока.
					bool close = count < ChunkSize || input.Read(lookahead, 0, 1) == 0;
					SendChunk(client, file, folder, storage, session, buffer, close, count);
					if (close)
						return;
					buffer[0] = lookahead[0];
					count = 1;
				}
			}
			finally
			{
				Sources.Return(buffer);
			}
		}

		internal static ReadMessage Read(CommandTcpSocketClient client, string file, string folder,
			string storage, long offset, long size, TcpReadBuffer destination = null)
		{
			var reply = client.SendReceive(new TcpCommonMessage
			{
				RequestId = Guid.NewGuid().ToString(),
				Type = TcpMessageType.Read,
				ReadCommand = new ReadMessage
				{
					FileId = file, FolderId = folder, StorageName = storage, Offset = offset, Length = size
				}
			}, destination);
			return TcpResponse.IsOk(reply) ? reply.ReadCommand : null;
		}

		internal static void Download(CommandTcpSocketClient client, string file, string folder,
			string storage, Func<long> getLength, Stream output)
		{
			// Встроенный сервер заполняет диапазон до конца файла. Для короткого
			// файла достаточно одного Read. Для полного блока ограничиваем дальнейшее
			// чтение снимком размера, даже если источник продолжает расти.
			long length = TcpResponse.ReadChunkSize;
			long offset = 0;
			while (offset < length)
			{
				using var buffer = new TcpReadBuffer();
				var read = Read(client, file, folder, storage, offset,
					Math.Min(TcpResponse.ReadChunkSize, length - offset), buffer);
				if (read?.Content == null)
					return;
				// Старый сервер возвращает файл целиком. Пропускаем уже записанное.
				int written = buffer.CopyTo(output, read.Content, read.IsPartial ? 0 : offset);
				if (!read.IsPartial || written == 0)
					return;
				if (offset == 0)
				{
					if (written < TcpResponse.ReadChunkSize && read.Length == TcpResponse.ReadChunkSize && read.Size <= written)
						return;
					length = getLength();
				}
				offset += written;
			}
		}

		private static void SendChunk(CommandTcpSocketClient client, string file, string folder,
			string storage, string session, byte[] bytes, bool close, int? count = null)
		{
			var request = new TcpCommonMessage
			{
				RequestId = Guid.NewGuid().ToString(),
				Type = TcpMessageType.Write,
				WriteCommand = new WriteMessage
				{
					FileId = file, FolderId = folder, StorageName = storage, SessionId = session,
					Content = bytes, BufferCount = count, IsClose = close
				}
			};
			TcpResponse.EnsureOk(client.SendReceive(request), "write");
		}

		// Json.NET отвечает за метаданные и экранирование. Base64 кодируем сразу
		// в свободную часть кадра без преобразования в UTF-16.
		private sealed class UploadWriter : JsonTextWriter
		{
			private readonly MemoryStream _frame;
			private readonly byte[] _buffer;
			private readonly WriteMessage _write;

			internal UploadWriter(StreamWriter writer, MemoryStream frame, byte[] buffer, WriteMessage write) : base(writer)
			{
				_frame = frame;
				_buffer = buffer;
				_write = write;
			}

			public override void WriteValue(byte[] value)
			{
				if (value == null || value.Length == 0)
				{
					base.WriteValue(value);
					return;
				}

				int count = ReferenceEquals(value, _write.Content) ? _write.BufferCount ?? value.Length : value.Length;
				base.WriteValue(Array.Empty<byte>());
				Flush();
				int start = (int)_frame.Position - 1;
				if (Base64.EncodeToUtf8(value.AsSpan(0, count), _buffer.AsSpan(start), out _, out int written) != OperationStatus.Done)
					throw new NotSupportedException("TCP frame buffer full");
				_frame.Position = start + written;
				_frame.WriteByte((byte)'"');
			}
		}

		// Отправляем только заполненную часть.
		internal static void SendFrame(Stream output, TcpCommonMessage request)
		{
			var frame = Encode(request, out var rented);
			try { output.Write(frame.Array, frame.Offset, frame.Count); }
			finally { Frames.Return(rented); }
		}

		// Кодировщик копирует вход в независимый кадр. Последний блок можно
		// вернуть сразу, даже когда 1024 клиента ещё ожидают подтверждения.
		internal sealed class UploadBuffer : IDisposable
		{
			internal byte[] Data { get; private set; }
			internal UploadBuffer(int capacity) => Data = Sources.Rent(capacity);
			public void Dispose()
			{
				if (Data == null) return;
				Sources.Return(Data);
				Data = null;
			}
		}

		internal static async ValueTask SendFrameAsync(Stream output, TcpCommonMessage request, UploadBuffer source, CancellationToken token)
		{
			if (JsonConvert.DefaultSettings != null) request.WriteCommand.MaterializeContent();
			var frame = Encode(request, out var rented);
			try
			{
				request.WriteCommand.Content = null;
				if (request.WriteCommand.IsClose) source.Dispose();
				await output.WriteAsync(frame.AsMemory(), token).ConfigureAwait(false);
			}
			finally { Frames.Return(rented); }
		}

		private static ArraySegment<byte> Encode(TcpCommonMessage request, out byte[] rented)
		{
			var buffer = rented = Frames.Rent(Base64.GetMaxEncodedToUtf8Length(request.WriteCommand.BufferCount ?? request.WriteCommand.Content.Length) + 2048);
			try
			{
				int length;
				try
				{
					using var frame = new MemoryStream(buffer);
					frame.Position = 5;
					using (var text = new StreamWriter(frame, Utf8, 256, true))
					using (var json = new UploadWriter(text, frame, buffer, request.WriteCommand))
						JsonSerializer.CreateDefault().Serialize(json, request);
					frame.WriteByte((byte)'#');
					length = (int)frame.Position;
				}
				catch (NotSupportedException)
				{
					// Нетипично длинные метаданные не помещаются в фиксированный буфер.
					request.WriteCommand.MaterializeContent();
					var fallback = Utf8.GetBytes(JsonConvert.SerializeObject(request)).AddHeader();
					return new ArraySegment<byte>(fallback);
				}
				buffer[0] = (byte)'@';
				BitConverter.TryWriteBytes(buffer.AsSpan(1, 4), length - 6);
				return new ArraySegment<byte>(buffer, 0, length);
			}
			catch
			{
				Frames.Return(buffer);
				throw;
			}
		}
	}
}
