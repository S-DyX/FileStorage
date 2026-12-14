using Newtonsoft.Json;
using System;
using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Impl.Connections
{
	internal static class TcpReadFrame
	{
		// 96 КиБ дают 128 КиБ Base64. Только последний блок может содержать '='.
		private const int ChunkSize = 96 * 1024;
		private static readonly ArrayPool<byte> Frames = ArrayPool<byte>.Create(256 * 1024, 16);
		private static readonly Encoding Utf8 = new UTF8Encoding(false);

		// Получаем точную позицию между кавычками пустого Content, не ищем
		// подстроку в JSON и не зависим от длины экранированных идентификаторов.
		private sealed class HeaderWriter : JsonTextWriter
		{
			private readonly MemoryStream _frame;
			internal int Split { get; private set; }

			internal HeaderWriter(StreamWriter writer, MemoryStream frame) : base(writer) => _frame = frame;

			public override void WriteValue(byte[] value)
			{
				base.WriteValue(value);
				if (Path == "ReadCommand.Content")
				{
					Flush();
					Split = checked((int)_frame.Position - 1);
				}
			}
		}

		internal static Task WriteAsync(Stream output, TcpCommonMessage reply, Stream input, int count) =>
			SendAsync(output, reply, input, count, CancellationToken.None);

		internal static async Task SendAsync(Stream output, TcpCommonMessage reply, Stream input, int count, CancellationToken token)
		{
			using var frame = new MemoryStream(512);
			frame.WriteByte((byte)'@');
			frame.Position = 5;
			int split;
			using (var text = new StreamWriter(frame, Utf8, 256, true))
			using (var json = new HeaderWriter(text, frame))
			{
				JsonSerializer.CreateDefault().Serialize(json, reply);
				split = json.Split;
			}
			if (split <= 5)
				throw new InvalidDataException("Missing ReadCommand.Content");

			int length = checked((int)(frame.Length - 5 + 4 * ((count + 2L) / 3)));
			frame.WriteByte((byte)'#');
			var bytes = frame.GetBuffer();
			BitConverter.TryWriteBytes(bytes.AsSpan(1, 4), length);
			if (count == 0)
			{
				await output.WriteAsync(bytes.AsMemory(0, (int)frame.Length), token).ConfigureAwait(false);
				return;
			}
			// Раздельные области позволяют кодировать вперёд без перемещения данных.
			int block = Math.Min(ChunkSize, count);
			int capacity = Base64.GetMaxEncodedToUtf8Length(block);
			var buffer = Frames.Rent(block + capacity + 1024);
			try
			{
				int prefix = split;
				if (prefix <= 1024) bytes.AsSpan(0, prefix).CopyTo(buffer);
				else
				{
					await output.WriteAsync(bytes.AsMemory(0, prefix), token).ConfigureAwait(false);
					prefix = 0;
				}
				int source = buffer.Length - block;
				while (count > 0)
				{
					int size = Math.Min(ChunkSize, count);
					int filled = 0;
					while (filled < size)
					{
						int n = await input.ReadAsync(buffer.AsMemory(source + filled, size - filled), token).ConfigureAwait(false);
						if (n == 0)
							throw new EndOfStreamException("File truncated during TCP transfer");
						filled += n;
					}
					if (Base64.EncodeToUtf8(buffer.AsSpan(source, size), buffer.AsSpan(prefix, capacity), out _, out int encoded) != OperationStatus.Done)
						throw new InvalidDataException("Base64 encoding failed");
					count -= size;
					int send = prefix + encoded;
					prefix = 0;
					if (count == 0 && frame.Length - split <= buffer.Length - send)
					{
						int suffix = (int)frame.Length - split;
						bytes.AsSpan(split, suffix).CopyTo(buffer.AsSpan(send));
						await output.WriteAsync(buffer.AsMemory(0, send + suffix), token).ConfigureAwait(false);
						return;
					}
					await output.WriteAsync(buffer.AsMemory(0, send), token).ConfigureAwait(false);
				}
			}
			finally
			{
				Frames.Return(buffer);
			}
			await output.WriteAsync(bytes.AsMemory(split, (int)frame.Length - split), token).ConfigureAwait(false);
		}
	}
}
