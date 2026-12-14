using System;
using System.IO;
using System.Buffers;

namespace FileStorage.Core.Helpers
{
	public static class StreamHelper
	{
		// Между блоками Windows может кратковременно блокировать временный файл.
		// Повторяем только открытие, никогда не повторяем запись уже принятых данных.
		internal static FileStream OpenAppend(string path)
		{
			for (int attempt = 0; ; attempt++)
			{
				try { return File.Open(path, FileMode.Append); }
				catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) && attempt < 4)
				{
					System.Threading.Thread.Sleep(2 << attempt);
				}
			}
		}

		internal static FileStream OpenComparison(string path)
		{
			for (int attempt = 0; ; attempt++)
			{
				try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1); }
				catch (Exception ex) when (WindowsRename.Retry(ex, attempt))
				{
					PublicationMetrics.Count(PublicationMetrics.CompareRetries);
					System.Threading.Thread.Sleep(2 << attempt);
				}
			}
		}

		public static void CopyStream(Stream instream, Stream outstream)
		{
			instream.CopyTo(outstream);
		}

		/// <summary>
		/// Побайтно сравнивает содержимое двух файлов
		/// </summary>
		public static bool FilesAreEqual(string fileName1, string fileName2)
		{
			const int blockSize = 64 * 1024;
			using (var stream1 = OpenComparison(fileName1))
			using (var stream2 = new FileStream(fileName2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
			{
				if (stream1.Length != stream2.Length)
					return false;

				// Один массив на обе половины. FileStream не буферизует данные повторно.
				var buffer = ArrayPool<byte>.Shared.Rent(2 * blockSize);
				try
				{
					var first = buffer.AsSpan(0, blockSize);
					var second = buffer.AsSpan(blockSize, blockSize);
					if (stream1.Length >= RepeatWrite.ProbeThreshold)
					{
						if (!Probe(stream1, stream2, stream1.Length - RepeatWrite.Sample, buffer) ||
							!Probe(stream1, stream2, stream1.Length / 2, buffer))
							return false;
						stream1.Position = stream2.Position = 0;
					}
					while (true)
					{
						int count = Fill(stream1, first);
						if (count != Fill(stream2, second) || !first[..count].SequenceEqual(second[..count]))
							return false;
						if (count == 0)
							return true;
					}
				}
				finally
				{
					ArrayPool<byte>.Shared.Return(buffer);
				}
			}
		}

		private static bool Probe(FileStream a, FileStream b, long offset, byte[] buffer)
		{
			a.Position = b.Position = offset;
			var left = buffer.AsSpan(0, RepeatWrite.Sample);
			var right = buffer.AsSpan(RepeatWrite.Sample, RepeatWrite.Sample);
			return Fill(a, left) == left.Length && Fill(b, right) == right.Length && left.SequenceEqual(right);
		}

		private static int Fill(FileStream stream, Span<byte> block)
		{
			int total = 0;
			while (total < block.Length)
			{
				int read = stream.Read(block[total..]);
				if (read == 0)
					break;
				total += read;
			}
			return total;
		}

		/// <summary>
		/// Читает из потока, пока буфер не заполнится или поток не закончится
		/// </summary>
		public static int ReadFull(Stream stream, byte[] buffer)
		{
			var total = 0;
			int read;
			while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
			{
				total += read;
			}
			return total;
		}
	}
}
