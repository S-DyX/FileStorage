using Newtonsoft.Json;
using System;
using System.Buffers;
using System.IO;
using System.Text;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	internal static class TcpTransfer
	{
		private const int ChunkSize = 64 * 1024;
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
			var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
			try
			{
				int count = 0;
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
					int next = count == ChunkSize ? input.ReadByte() : -1;
					var chunk = count == buffer.Length ? buffer : buffer.AsSpan(0, count).ToArray();
					SendChunk(client, file, folder, storage, session, chunk, next < 0);
					if (next < 0)
						return;
					buffer[0] = (byte)next;
					count = 1;
				}
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		private static void SendChunk(CommandTcpSocketClient client, string file, string folder,
			string storage, string session, byte[] bytes, bool close)
		{
			var request = new TcpCommonMessage
			{
				RequestId = Guid.NewGuid().ToString(),
				Type = TcpMessageType.Write,
				WriteCommand = new WriteMessage
				{
					FileId = file, FolderId = folder, StorageName = storage, SessionId = session,
					Content = bytes, IsClose = close
				}
			};
			TcpResponse.EnsureOk(client.SendReceive(request), "write");
		}

		// Json.NET пишет Base64 сразу в UTF-8 кадр. Отправляем только заполненную часть.
		internal static void SendFrame(Stream output, TcpCommonMessage request)
		{
			var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
			try
			{
				int length;
				try
				{
					using var frame = new MemoryStream(buffer);
					frame.Position = 5;
					using (var text = new StreamWriter(frame, Utf8, 1024, true))
					using (var json = new JsonTextWriter(text))
						JsonSerializer.CreateDefault().Serialize(json, request);
					frame.WriteByte((byte)'#');
					length = (int)frame.Position;
				}
				catch (NotSupportedException)
				{
					// Нетипично длинные метаданные не помещаются в фиксированный буфер.
					var fallback = Utf8.GetBytes(JsonConvert.SerializeObject(request)).AddHeader();
					output.Write(fallback, 0, fallback.Length);
					return;
				}
				buffer[0] = (byte)'@';
				BitConverter.TryWriteBytes(buffer.AsSpan(1, 4), length - 6);
				output.Write(buffer, 0, length);
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}
	}
}
