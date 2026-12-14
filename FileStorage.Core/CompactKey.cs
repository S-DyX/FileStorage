using System;
using System.IO;
using System.Runtime.InteropServices;

namespace FileStorage.Core
{
	// Стандартное имя — 40 шестнадцатеричных цифр. Все прочие имена, в том числе
	// смешанный регистр, сохраняем без преобразований. Хеш таблицы не заменяет ключ.
	internal readonly struct CompactKey
	{
		[Flags]
		private enum Format : byte { Hex = 1, Lower = 2, Archive = 4, Sharded = 8 }

		private readonly string _prefix;
		// Группируем поля без ссылок, чтобы CLR не вставляла выравнивание между ними.
		private readonly record struct Payload(Digest Digest, Format Format);
		private readonly Payload _payload;
		private Digest _digest => _payload.Digest;
		private Format _format => _payload.Format;
		private const int HexLength = 40;
		private const int ShardLength = 10;

		private CompactKey(string prefix, Digest digest, Format format)
		{
			_prefix = prefix;
			_payload = new Payload(digest, format);
		}

		internal static bool TryParseId(ReadOnlySpan<char> id, out CompactKey key)
		{
			if (id.Length == HexLength && Digest.TryRead(id, out var digest, out bool lower))
			{
				key = new CompactKey(string.Empty, digest, lower ? Format.Hex | Format.Lower : Format.Hex);
				return true;
			}
			key = default;
			return false;
		}

		internal static CompactKey Create(string key, bool path, ref string lastPrefix)
		{
			int end = key.Length;
			var format = Format.Hex;
			if (path && key.EndsWith(".zip", StringComparison.Ordinal))
			{
				end -= 4;
				format |= Format.Archive;
			}
			int offset = end - HexLength;
			if (offset < 0 || (offset != 0 && !path))
				return new CompactKey(key, default, 0);

			var hex = key.AsSpan(offset, HexLength);
			if (!Digest.TryRead(hex, out var digest, out bool lower))
				return new CompactKey(key, default, 0);
			if (lower)
				format |= Format.Lower;

			if (offset >= ShardLength && IsShard(key.AsSpan(offset - ShardLength, ShardLength), hex))
			{
				offset -= ShardLength;
				format |= Format.Sharded;
			}
			// Обычно миллионы путей начинаются с одного корня. Не создаём пул
			// всех каталогов: у папочного хранилища каталог может быть уникальным.
			if (offset == 0)
				return new CompactKey(string.Empty, digest, format);
			if (!key.AsSpan(0, offset).SequenceEqual(lastPrefix.AsSpan()))
				lastPrefix = key.Substring(0, offset);
			return new CompactKey(lastPrefix, digest, format);
		}

		private static bool IsShard(ReadOnlySpan<char> path, ReadOnlySpan<char> hex)
		{
			char sep = Path.DirectorySeparatorChar;
			return path[1] == sep && path[3] == sep && path[5] == sep && path[9] == sep
				&& path[0] == hex[0] && path[2] == hex[1] && path[4] == hex[2]
				&& path.Slice(6, 3).SequenceEqual(hex.Slice(3, 3));
		}

		private int Length => _prefix.Length + HexLength +
			((_format & Format.Sharded) != 0 ? ShardLength : 0) +
			((_format & Format.Archive) != 0 ? 4 : 0);

		// Снимок хранит только данные ключа. Хеш строк пересчитывается в новом процессе.
		private const byte PlainSave = 0x80;

		internal bool WriteId(BinaryWriter writer, bool plain)
		{
			plain &= _format != 0;
			writer.Write((byte)((byte)_format | (plain ? PlainSave : 0)));
			if (_format == 0) writer.Write(_prefix);
			else
			{
				var digest = _digest;
				writer.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref digest, 1)));
			}
			return plain;
		}

		internal static CompactKey ReadId(BinaryReader reader, Span<char> buffer, Span<byte> row,
			out int hash, out bool plain)
		{
			byte header = reader.ReadByte();
			plain = (header & PlainSave) != 0;
			var format = (Format)(header & ~PlainSave);
			if (format == 0)
			{
				if (plain) throw new InvalidDataException();
				string id = reader.ReadString();
				hash = StringComparer.Ordinal.GetHashCode(id);
				return new CompactKey(id, default, 0);
			}
			if (format != Format.Hex && format != (Format.Hex | Format.Lower)) throw new InvalidDataException();
			var bytes = plain ? row : row.Slice(0, 20);
			while (!bytes.IsEmpty)
			{
				int read = reader.Read(bytes);
				if (read == 0) throw new EndOfStreamException();
				bytes = bytes.Slice(read);
			}
			var digest = MemoryMarshal.Read<Digest>(row);
			digest.Write(buffer, (format & Format.Lower) != 0);
			hash = string.GetHashCode(buffer, StringComparison.Ordinal);
			return new CompactKey(string.Empty, digest, format);
		}

		internal bool TryWriteId(Span<char> id)
		{
			if ((_format & Format.Hex) == 0 || _prefix.Length != 0 || Length != HexLength) return false;
			_digest.Write(id, (_format & Format.Lower) != 0);
			return true;
		}

		internal bool Matches(ReadOnlySpan<char> key)
		{
			if (_format == 0)
				return key.SequenceEqual(_prefix.AsSpan());
			if (key.Length != Length || !key.StartsWith(_prefix, StringComparison.Ordinal))
				return false;
			if ((_format & Format.Archive) != 0 && !key.EndsWith(".zip", StringComparison.Ordinal))
				return false;
			var suffix = key.Slice(_prefix.Length);
			bool sharded = (_format & Format.Sharded) != 0;
			var hex = suffix.Slice(sharded ? ShardLength : 0, HexLength);
			return (!sharded || IsShard(suffix, hex)) && _digest.Matches(hex, (_format & Format.Lower) != 0);
		}

		internal bool StartsWith(string prefix)
		{
			if (_format == 0 || prefix.Length <= _prefix.Length)
				return _prefix.StartsWith(prefix, StringComparison.Ordinal);
			if (prefix.Length > Length || !prefix.StartsWith(_prefix, StringComparison.Ordinal))
				return false;
			Span<char> suffix = stackalloc char[HexLength + ShardLength + 4];
			WriteSuffix(suffix.Slice(0, Length - _prefix.Length));
			return suffix.StartsWith(prefix.AsSpan(_prefix.Length));
		}

		public override string ToString() => _format == 0 ? _prefix :
			string.Create(Length, this, static (span, key) =>
			{
				key._prefix.AsSpan().CopyTo(span);
				key.WriteSuffix(span.Slice(key._prefix.Length));
			});

		private void WriteSuffix(Span<char> target)
		{
			bool sharded = (_format & Format.Sharded) != 0;
			var hex = target.Slice(sharded ? ShardLength : 0, HexLength);
			_digest.Write(hex, (_format & Format.Lower) != 0);
			if (sharded)
			{
				target[0] = hex[0];
				target[2] = hex[1];
				target[4] = hex[2];
				target[1] = target[3] = target[5] = target[9] = Path.DirectorySeparatorChar;
				hex.Slice(3, 3).CopyTo(target.Slice(6));
			}
			if ((_format & Format.Archive) != 0)
				".zip".AsSpan().CopyTo(target.Slice(target.Length - 4));
		}

		// Только представление в памяти, не формат файла.
		[StructLayout(LayoutKind.Sequential)]
		private record struct Digest(uint A, uint B, uint C, uint D, uint E)
		{
			// Два символа UTF-16 на байт. При поиске сравниваем непосредственно
			// с исходной строкой, без временной строки и без декодирования ключа.
			private static readonly uint[] UpperPairs = Pairs("0123456789ABCDEF");
			private static readonly uint[] LowerPairs = Pairs("0123456789abcdef");

			private static uint[] Pairs(string alphabet)
			{
				var pairs = new uint[256];
				var chars = MemoryMarshal.Cast<uint, char>(pairs.AsSpan());
				for (int i = 0; i < pairs.Length; i++)
				{
					chars[2 * i] = alphabet[i >> 4];
					chars[2 * i + 1] = alphabet[i & 15];
				}
				return pairs;
			}

			// Старшие биты отмечают регистр A-F. Смешанный регистр оставляем строкой.
			private static readonly byte[] Nibbles = CreateNibbles();

			private static byte[] CreateNibbles()
			{
				var digits = new byte[128];
				Array.Fill(digits, byte.MaxValue);
				for (int i = 0; i < 10; i++) digits['0' + i] = (byte)i;
				for (int i = 0; i < 6; i++)
				{
					digits['a' + i] = (byte)(0x10 | (10 + i));
					digits['A' + i] = (byte)(0x20 | (10 + i));
				}
				return digits;
			}

			internal static bool TryRead(ReadOnlySpan<char> hex, out Digest digest, out bool lower)
			{
				digest = default;
				lower = false;
				var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref digest, 1));
				int flags = 0;
				for (int i = 0; i < bytes.Length; i++)
				{
					int a = hex[i * 2], b = hex[i * 2 + 1];
					if ((a | b) >= Nibbles.Length) return false;
					int high = Nibbles[a], low = Nibbles[b];
					flags |= high | low;
					bytes[i] = (byte)(((high & 15) << 4) | (low & 15));
				}
				lower = (flags & 0x10) != 0;
				return (flags & 0x30) != 0x30;
			}

			internal bool Matches(ReadOnlySpan<char> hex, bool lower)
			{
				var table = lower ? LowerPairs : UpperPairs;
				var pairs = MemoryMarshal.Cast<char, uint>(hex);
				var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref this, 1));
				for (int i = 0; i < bytes.Length; i++)
					if (pairs[i] != table[bytes[i]])
						return false;
				return true;
			}

			internal void Write(Span<char> target, bool lower)
			{
				var table = lower ? LowerPairs : UpperPairs;
				var pairs = MemoryMarshal.Cast<char, uint>(target);
				var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref this, 1));
				for (int i = 0; i < bytes.Length; i++)
					pairs[i] = table[bytes[i]];
			}
		}
	}
}
