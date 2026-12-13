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
		private readonly Digest _digest;
		private readonly Format _format;
		private const int HexLength = 40;
		private const int ShardLength = 10;

		private CompactKey(string prefix, Digest digest, Format format)
		{
			_prefix = prefix;
			_digest = digest;
			_format = format;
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

			internal static bool TryRead(ReadOnlySpan<char> hex, out Digest digest, out bool lower)
			{
				digest = default;
				var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref digest, 1));
				lower = false;
				bool upper = false;
				for (int i = 0; i < hex.Length; i++)
				{
					char c = hex[i];
					int digit = c - '0';
					if ((uint)digit > 9)
					{
						digit = (c | 32) - 'a';
						if ((uint)digit > 5)
							return false;
						digit += 10;
						lower |= c >= 'a';
						upper |= c <= 'F';
					}
					bytes[i / 2] = (byte)((bytes[i / 2] << 4) | digit);
				}
				return !(lower && upper);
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
