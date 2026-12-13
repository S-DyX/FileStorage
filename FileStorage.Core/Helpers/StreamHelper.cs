using System;
using System.IO;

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

		public static void CopyStream(Stream instream, Stream outstream)
		{
			instream.CopyTo(outstream);
		}

		/// <summary>
		/// Побайтно сравнивает содержимое двух файлов
		/// </summary>
		public static bool FilesAreEqual(string fileName1, string fileName2)
		{
			const int bufferSize = 81920;
			using (var stream1 = new FileStream(fileName1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize))
			using (var stream2 = new FileStream(fileName2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize))
			{
				if (stream1.Length != stream2.Length)
					return false;

				var buffer1 = new byte[bufferSize];
				var buffer2 = new byte[bufferSize];
				while (true)
				{
					var read1 = ReadFull(stream1, buffer1);
					var read2 = ReadFull(stream2, buffer2);
					if (read1 != read2)
						return false;
					if (read1 == 0)
						return true;
					if (!buffer1.AsSpan(0, read1).SequenceEqual(buffer2.AsSpan(0, read2)))
						return false;
				}
			}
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
