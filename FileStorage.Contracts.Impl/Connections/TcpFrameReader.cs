using System;
using System.Collections.Generic;
using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace FileStorage.Contracts.Impl.Connections
{
	/// <summary>
	/// Собирает кадры протокола ('@' + длина Int32 + UTF-8 данные + '#') из потока байт.
	/// Неполный кадр остаётся в буфере до следующего чтения. Раньше кадр считался полным, когда данных
	/// было больше длины, хотя он занимает длину + 6 байт: буфер очищался, и неполная команда терялась.
	/// </summary>
	public sealed class TcpFrameReader
	{
		private const int HeaderSize = 5;
		internal const int InitialBufferSize = 8 * 1024;

		/// <summary>
		/// Наибольший принимаемый кадр. Клиент пишет файл блоками до 256 КиБ,
		/// поэтому 16 МБ хватает с запасом. Кадр с файлом целиком занимал при разборе несколько размеров
		/// файла (буфер, строка команды, base64-токен, массив) на каждое соединение и приводил к OOM.
		/// </summary>
		public const int MaxFrameSize = 16 * 1024 * 1024;

		/// <summary>
		/// Длина больше этой — точно не заголовок кадра, а случайный '@' в потоке: ищем следующий.
		/// Длина между <see cref="MaxFrameSize"/> и этим значением считается настоящим, но слишком большим кадром.
		/// </summary>
		private const int MaxPlausibleFrameSize = 512 * 1024 * 1024;

		private const int IdleSize = 512;
		// Большие кадры ограничены LargeFrames. Не оставляем по массиву LOH
		// каждого размера в локальном кеше каждого рабочего потока.
		private static readonly ArrayPool<byte> Frames = ArrayPool<byte>.Create(512 * 1024, 8);
		private byte[] _buffer;

		public TcpFrameReader() => _buffer = new byte[IdleSize];

		// Долгое ожидание ReadAsync не должно закреплять объекты в поколении 0.
		internal TcpFrameReader(bool poolWrites)
		{
			_buffer = GC.AllocateArray<byte>(IdleSize, pinned: true);
			PoolWrites = poolWrites;
		}
		private int _count;
		private byte[] _smallBuffer;

		// Буфер больших команд арендуется только для внутреннего TCP-цикла.
		// Публичный Append не требует нового контракта Dispose.
		internal void ReleaseBuffer()
		{
			if (_smallBuffer == null)
				return;
			var large = _buffer;
			_buffer = _smallBuffer;
			_smallBuffer = null;
			Frames.Return(large);
		}

		/// <summary>
		/// Добавляет прочитанные байты и возвращает команды из всех полностью полученных кадров
		/// </summary>
		public List<string> Append(byte[] data, int count)
		{
			EnsureCapacity(_count + count, false);
			Buffer.BlockCopy(data, 0, _buffer, _count, count);
			return Parse(count, static (buffer, offset, length) => Encoding.UTF8.GetString(buffer, offset, length));
		}

		// Встроенный обработчик принимает данные сразу в свободный хвост кадра.
		// Если заголовок уже задаёт большой кадр, ждём слот с буфером 512 байт.
		// Промежуточный буфер 8 КиБ на каждого ожидающего не нужен.
		internal bool NeedsLargeBuffer => _count >= IdleSize &&
			BitConverter.ToInt32(_buffer, 1) > InitialBufferSize - HeaderSize - 1;

		internal Memory<byte> ReceiveBuffer()
		{
			// Вызывается после получения разрешения на расширение.
			int required = _count + 1;
			if (_count >= IdleSize && !NeedsLargeBuffer)
				required = InitialBufferSize;
			else if (NeedsLargeBuffer)
			{
				int length = BitConverter.ToInt32(_buffer, 1);
				if (length > 0 && length < 512 * 1024)
					required = Math.Max(required, length + HeaderSize + 1);
			}
			EnsureCapacity(required, true);
			int available = required > _count + 1 ? required - _count : 64 * 1024;
			return _buffer.AsMemory(_count, Math.Min(_buffer.Length - _count, available));
		}

		internal List<string> ParseText(int count) =>
			Parse(count, static (buffer, offset, length) => Encoding.UTF8.GetString(buffer, offset, length), pool: true);

		// Один заём на пачку. Массив остаётся у обработчика до отправки всех ответов.
		private static readonly ArrayPool<byte> Payloads = ArrayPool<byte>.Create(256 * 1024, 16);
		private byte[] _payload;
		internal bool PoolWrites { get; set; }

		internal void ReleasePayload()
		{
			if (_payload == null)
				return;
			Payloads.Return(_payload);
			_payload = null;
		}

		private bool TryDecode(ReadOnlySpan<byte> value, out byte[] bytes, out int length)
		{
			if (PoolWrites && _payload == null && value.Length >= 4096 && value.Length <= Base64.GetMaxEncodedToUtf8Length(256 * 1024) &&
				value.Length % 4 == 0)
			{
				length = value.Length / 4 * 3;
				if (value[^1] == '=') length--;
				if (value[^2] == '=') length--;
				_payload = Payloads.Rent(length);
				if (Base64.DecodeFromUtf8(value, _payload, out int used, out int written) == OperationStatus.Done &&
					used == value.Length && written == length)
				{
					bytes = _payload;
					return true;
				}
				ReleasePayload();
			}
			length = 0;
			bytes = null;
			return false;
		}

		private Func<byte[], int, int, (string Json, byte[] Content, int Count)> _parseRequest;

		internal List<(string Json, byte[] Content, int Count)> ParseReceived(int count) =>
			Parse(count, _parseRequest ??= ParseRequest, pool: true);

		private (string Json, byte[] Content, int Count) ParseRequest(byte[] buffer, int offset, int length)
		{
			// Для обычного Write декодируем только Content, остальное по-прежнему
			// разбирает Json.NET. Не меняем кадр до успешного разбора Base64.
			var body = buffer.AsSpan(offset, length);
			if (length > 1024)
			{
				try
				{
					var reader = new Utf8JsonReader(body);
					bool write = false;
					while (reader.Read())
					{
						if (reader.TokenType != JsonTokenType.PropertyName)
							continue;
						if (reader.CurrentDepth == 1)
							write = reader.ValueTextEquals("WriteCommand");
						if (!write || reader.CurrentDepth != 2 || !reader.ValueTextEquals("Content"))
							continue;
						int start = (int)reader.BytesConsumed + 1;
						int end = start <= body.Length && body[start - 1] == '"'
							? body[start..].IndexOf((byte)'"') : -1;
						if (end >= 0 && TryDecode(body.Slice(start, end), out var bytes, out int count))
							end += start;
						else if (reader.Read() && reader.TokenType == JsonTokenType.String &&
							reader.TryGetBytesFromBase64(out bytes))
						{
							count = bytes.Length;
							start = (int)reader.TokenStartIndex + 1;
							end = (int)reader.BytesConsumed - 1;
						}
						else break;
						body.Slice(end).CopyTo(body.Slice(start));
						return (Encoding.UTF8.GetString(body.Slice(0, length - end + start)), bytes, count);
					}
				}
				catch (JsonException) { /* Сохраняем обработку ошибок в MapData. */ }
			}
			return (Encoding.UTF8.GetString(body), null, 0);
		}

		private List<T> Parse<T>(int count, Func<byte[], int, int, T> parse, bool pool = false)
		{
			_count += count;

			var commands = new List<T>();
			var position = 0;
			while (true)
			{
				// ищем начало кадра
				while (position < _count && _buffer[position] != (byte)'@')
					position++;
				if (_count - position < HeaderSize)
					break;

				var size = BitConverter.ToInt32(_buffer, position + 1);
				if (size < 0 || size > MaxPlausibleFrameSize)
				{
					// не заголовок — ищем следующий '@'
					position++;
					continue;
				}
				if (size > MaxFrameSize)
				{
					// не копим кадр в памяти; соединение закрывается вызывающим кодом
					_count = 0;
					ReleaseBuffer();
					_buffer = new byte[IdleSize];
					throw new TcpFrameTooLargeException(size, MaxFrameSize);
				}

				var end = position + HeaderSize + size;
				if (end >= _count)
					break;

				if (_buffer[end] != (byte)'#')
				{
					position++;
					continue;
				}

				var command = parse(_buffer, position + HeaderSize, size);
				if (command is string text ? !string.IsNullOrWhiteSpace(text) : size != 0)
					commands.Add(command);
				position = end + 1;
			}

			// сдвигаем неразобранный остаток в начало буфера
			if (position > 0)
			{
				Buffer.BlockCopy(_buffer, position, _buffer, 0, _count - position);
				_count -= position;
			}
			// после большого кадра не держим большой буфер
			if (pool && _buffer.Length > IdleSize && _count < IdleSize)
			{
				var small = _smallBuffer ?? new byte[IdleSize];
				Buffer.BlockCopy(_buffer, 0, small, 0, _count);
				ReleaseBuffer();
				_buffer = small;
			}
			else if (pool && _buffer.Length > InitialBufferSize && !NeedsLargeBuffer)
			{
				// Следующий кадр может быть склеен с большим. Не удерживаем
				// большой массив после освобождения разрешения LargeFrames.
				var tail = Frames.Rent(InitialBufferSize);
				Buffer.BlockCopy(_buffer, 0, tail, 0, _count);
				ReleaseBuffer();
				_smallBuffer = _buffer.Length == IdleSize ? _buffer : new byte[IdleSize];
				_buffer = tail;
			}
			else if (_count == 0 && _buffer.Length > InitialBufferSize * 16)
				_buffer = new byte[IdleSize];

			return commands;
		}

		private void EnsureCapacity(int required, bool pool)
		{
			if (required <= _buffer.Length)
				return;
			var size = _buffer.Length;
			while (size < required)
				size = size > int.MaxValue / 2 ? required : size * 2;
			if (pool)
				size = Math.Min(size, MaxFrameSize + HeaderSize + 1);
			if (!pool || size > 512 * 1024)
			{
				if (_smallBuffer == null)
					Array.Resize(ref _buffer, size);
				else
				{
					var expanded = new byte[size];
					Buffer.BlockCopy(_buffer, 0, expanded, 0, _count);
					ReleaseBuffer();
					_buffer = expanded;
				}
				return;
			}
			var rented = Frames.Rent(size);
			Buffer.BlockCopy(_buffer, 0, rented, 0, _count);
			ReleaseBuffer();
			_smallBuffer = _buffer;
			_buffer = rented;
		}
	}
}
