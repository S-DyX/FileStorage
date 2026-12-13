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
		// 48 КиБ дают 64 КиБ Base64. Только последний блок может содержать '='.
		private const int ChunkSize = 48 * 1024;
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
			using (var text = new StreamWriter(frame, Utf8, 1024, true))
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
			await output.WriteAsync(bytes.AsMemory(0, split), token).ConfigureAwait(false);
			var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
			try
			{
				while (count > 0)
				{
					int size = Math.Min(ChunkSize, count);
					int filled = 0;
					while (filled < size)
					{
						int n = await input.ReadAsync(buffer.AsMemory(filled, size - filled), token).ConfigureAwait(false);
						if (n == 0)
							throw new EndOfStreamException("File truncated during TCP transfer");
						filled += n;
					}
					if (Base64.EncodeToUtf8InPlace(buffer, size, out int encoded) != OperationStatus.Done)
						throw new InvalidDataException("Base64 encoding failed");
					await output.WriteAsync(buffer.AsMemory(0, encoded), token).ConfigureAwait(false);
					count -= size;
				}
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}
			await output.WriteAsync(bytes.AsMemory(split, (int)frame.Length - split), token).ConfigureAwait(false);
		}
	}
}
