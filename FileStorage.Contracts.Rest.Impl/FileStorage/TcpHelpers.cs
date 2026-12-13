using System;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	/// <summary>
	/// Разбор ответов TCP-сервера
	/// </summary>
	internal static class TcpResponse
	{
		/// <summary>
		/// Размер блока при чтении файла по TCP
		/// </summary>
		public const int ReadChunkSize = 1024 * 1024;

		public static bool IsOk(TcpCommonMessage data)
		{
			return data != null
				&& data.Error == null
				&& data.Type != TcpMessageType.BadRequest
				&& data.Type != TcpMessageType.Unauthorized
				&& data.Type != TcpMessageType.InternalServerError;
		}

		/// <summary>
		/// Исключение, если сервер не ответил или ответил ошибкой (раньше такие ответы игнорировались)
		/// </summary>
		public static void EnsureOk(TcpCommonMessage data, string operation)
		{
			if (data == null)
				throw new InvalidOperationException($"FileStorage: no response to {operation}");
			if (!IsOk(data))
				throw new InvalidOperationException($"FileStorage: {operation} failed: {data.Error?.Error ?? data.Type.ToString()}");
		}

		/// <summary>
		/// Часть файла из ответа на команду Read. Новый сервер возвращает только запрошенную часть (IsPartial),
		/// старый — файл целиком; тогда нужная часть вырезается здесь.
		/// </summary>
		public static byte[] GetRange(ReadMessage read, long offset, long size)
		{
			var content = read?.Content;
			if (content == null)
				return null;
			if (read.IsPartial)
				return content;
			if (offset >= content.Length)
				return new byte[0];
			var count = (int)Math.Min(size, content.Length - offset);
			if (offset == 0 && count == content.Length)
				return content;
			var result = new byte[count];
			Buffer.BlockCopy(content, (int)offset, result, 0, count);
			return result;
		}
	}
}
