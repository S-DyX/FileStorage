using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	public static class ByteHelper
	{

		public static List<byte[]> GetVideoCommands(this byte[] bytesFrom)
		{
			var images = new List<byte[]>();
			var len = bytesFrom.Length;
			for (var index = 0; index < len - 1; index++)
			{
				var b = bytesFrom[index];
				if (b == 123 && bytesFrom[index + 1] == '@')
				{
					var startIndex = index + 2;
					var timestamp = BitConverter.ToInt64(bytesFrom, startIndex);
					startIndex += 8;
					var size = BitConverter.ToInt32(bytesFrom, startIndex);
					startIndex += 4;
					var endIndex = startIndex + size;

					if (size > 0 && endIndex < len && bytesFrom[endIndex] == '#')
					{
						var image = new byte[size];
						Array.Copy(bytesFrom, startIndex, image, 0, size);
						images.Add(image);
						index = endIndex;
					}
				}
			}

			return images;
		}
		public static List<byte[]> GetAudioCommands(this byte[] bytesFrom)
		{
			var images = new List<byte[]>();
			var len = bytesFrom.Length;
			for (var index = 0; index < len - 1; index++)
			{
				var b = bytesFrom[index];
				if (b == 123 && bytesFrom[index + 1] == '@')
				{
					var startIndex = index + 2;
					var timestamp = BitConverter.ToInt64(bytesFrom, startIndex);
					startIndex += 8;
					var size = BitConverter.ToInt32(bytesFrom, startIndex);
					startIndex += 4;
					var endIndex = startIndex + size;

					if (size > 0 && endIndex < len && bytesFrom[endIndex] == '#')
					{
						var image = new byte[size];
						Array.Copy(bytesFrom, startIndex, image, 0, size);
						images.Add(image);
						index = endIndex;
					}
				}
			}

			return images;
		}
		public static byte[] GetCommonMessage(this TcpCommonMessage message)
		{
			message.RequestId = Guid.NewGuid().ToString();
			var serialize = JsonConvert.SerializeObject(message);
			var bytes = System.Text.Encoding.UTF8.GetBytes(serialize);
			return bytes;
		}
		public static bool IsReadToEndCommands(this List<byte> bytes)
		{
			// Кадр полный, когда получены все длина + 6 байт ('@' + Int32 + данные + '#').
			// Раньше было достаточно больше «длины» байт, и неполный ответ считался полным.
			if (bytes.Count < 5 || bytes[0] != '@')
				return false;
			var size = BitConverter.ToInt32(new[] { bytes[1], bytes[2], bytes[3], bytes[4] }, 0);
			return size >= 0 && bytes.Count >= (long)size + 6;
		}

		public static string[] GetCommands(this byte[] bytes)
		{
			if (bytes == null)
				return new string[0];

			var result = new List<string>();
			for (int i = 0; i + 5 <= bytes.Length; i++)
			{
				if (bytes[i] == '@')
				{
					var size = BitConverter.ToInt32(bytes, i + 1);
					var skip = i + 1 + 4;
					// раньше конец считался как skip + i + size — для всех кадров, кроме первого, неверно
					var end = (long)skip + size;
					if (size >= 0 && bytes.Length > end && bytes[end] == '#')
					{
						// строка — прямо из массива, без Skip/Take/ToArray
						var command = Encoding.UTF8.GetString(bytes, skip, size);
						result.Add(command);
						i = (int)end;
					}
				}
			}

			return result.ToArray();
		}

		/// <summary>
		/// Читает поток блоками по chunkSize байт и передаёт каждый блок в write; у последнего блока close = true.
		/// Блок отправляется только после чтения следующего, поэтому последний блок известен заранее и не нужен
		/// stream.Length. Раньше при размере потока, кратном размеру блока, последний блок уходил без признака
		/// закрытия, а неполное чтение посреди потока закрывало файл раньше времени.
		/// Пустой поток, как и раньше, ничего не отправляет.
		/// </summary>
		public static void WriteChunks(this Stream stream, int chunkSize, Action<byte[], bool> write)
		{
			WriteChunksCore(stream, chunkSize, write, false);
		}

		// REST serializes each block before returning. Public callbacks may retain their array.
		internal static void WriteChunksCore(this Stream stream, int chunkSize, Action<byte[], bool> write, bool reuse)
		{
			var buffer = new byte[chunkSize];
			var next = new byte[chunkSize];
			var count = ReadFull(stream, buffer);
			while (count > 0)
			{
				var nextCount = ReadFull(stream, next);
				var chunk = reuse && count == chunkSize ? buffer : buffer.AsSpan(0, count).ToArray();
				write(chunk, nextCount == 0);

				var tmp = buffer;
				buffer = next;
				next = tmp;
				count = nextCount;
			}
		}

		private static int ReadFull(Stream stream, byte[] buffer)
		{
			var total = 0;
			int read;
			while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
			{
				total += read;
			}
			return total;
		}

		public static string GetHash(this string value)
		{
			if (string.IsNullOrEmpty(value))
				return string.Empty;
			var encoder = new ASCIIEncoding();
			var passwordBytes = encoder.GetBytes(value);
			using (var shaBuilder = SHA512.Create())
			{
				var hash = shaBuilder.ComputeHash(passwordBytes);
				return Convert.ToBase64String(hash);
			}
		}
		public static string ToStr(this byte[] source)
		{
			var sBuilder = new StringBuilder(256);
			foreach (byte t in source)
			{
				sBuilder.Append(t.ToString("x2"));
			}
			return sBuilder.ToString();
		}

		public static string GetHashMd5(this string value)
		{
			if (string.IsNullOrEmpty(value))
				return string.Empty;
			var encoder = new ASCIIEncoding();
			var passwordBytes = encoder.GetBytes(value);
			using (var shaBuilder = MD5.Create())
			{
				var hash = shaBuilder.ComputeHash(passwordBytes);
				return hash.ToStr();
			}
		}
		public static byte[] GetBytes<TStruct>(this TStruct str) where TStruct : struct
		{
			int size = Marshal.SizeOf(str);
			byte[] arr = new byte[size];

			IntPtr ptr = Marshal.AllocHGlobal(size);
			Marshal.StructureToPtr(str, ptr, true);
			Marshal.Copy(ptr, arr, 0, size);
			Marshal.FreeHGlobal(ptr);
			return arr;
		}

		public static List<TStruct> FromBytes<TStruct>(this byte[] arr, int offset = 0) where TStruct : struct
		{
			var value = new TStruct();
			var structureType = value.GetType();
			var size = Marshal.SizeOf(value);

			if (size == 0)
				return null;

			var len = arr.Length / size;
			var result = new List<TStruct>(len);

			while (offset < arr.Length)
			{
				IntPtr ptr = Marshal.AllocHGlobal(size);
				Marshal.Copy(arr, offset, ptr, size);
				value = (TStruct)Marshal.PtrToStructure(ptr, structureType);
				Marshal.FreeHGlobal(ptr);

				result.Add(value);
				offset += size;
			}


			return result;
		}
		public static string ToHexString(byte[] bytes)
		{
			String byteArrayStr = String.Join(" ", bytes.Select(b => $"{b:X2}"));
			return byteArrayStr;
		}

	}
}
