using System;
using System.Buffers;
using System.IO;
using System.Text;

namespace FileStorage.Core.Helpers
{
	// Roots already end in a separator. Build the directory and file in one pass,
	// or write the same layout into a short-lived span for an index lookup.
	internal readonly struct StoragePath
	{
		internal const string FolderDirectory = ".fs-folders";
		private const int StackLimit = 512;
		private readonly string _root, _id, _file;
		private readonly int _levels, _start, _count, _directoryLength;
		private readonly bool _encoded, _separator;
		private int Length => _directoryLength + (_separator ? 1 : 0) + _file.Length;

		internal StoragePath(string root, string id, string file, int depth, int elements, bool encoded = false)
		{
			ArgumentNullException.ThrowIfNull(id);
			_root = root;
			_id = id;
			_file = file;
			_encoded = encoded;
			_levels = _start = 0;
			char last = root[^1];
			if (encoded)
			{
				_count = Encoding.UTF8.GetByteCount(id);
				_directoryLength = checked(root.Length + FolderDirectory.Length + 2 + 2 * _count);
				last = 'f'; // Neither the prefix nor the hex digits end in a separator.
			}
			else
			{
				// Depth 1 historically skips the first character. At depth > 1 a
				// prefix no longer than the depth places the file in the root.
				int limit = Math.Min(elements, id.Length);
				if (depth > 1)
				{
					_count = limit > depth ? limit : 0;
					_levels = _count == 0 ? 0 : depth;
				}
				else
				{
					_start = Math.Min(depth, id.Length);
					_count = Math.Min(limit, id.Length - _start);
					if (_start < 0 || _count < 0) throw new ArgumentOutOfRangeException();
				}
				_directoryLength = checked(root.Length + _levels + _count);
				if (_count != 0) last = id[_start + _count - 1];
			}
			_separator = file.Length != 0 && !IsSeparator(last) && !IsSeparator(file[0]);
		}

		private static bool IsSeparator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

		internal string DirectoryName() => _directoryLength == _root.Length ? _root :
			string.Create(_directoryLength, this, static (span, path) => path.WriteDirectory(span));

		internal string FullName() => string.Create(Length, this, static (span, path) => path.Write(span));

		private void Write(Span<char> destination)
		{
			WriteDirectory(destination[.._directoryLength]);
			if (_separator) destination[_directoryLength] = Path.DirectorySeparatorChar;
			_file.AsSpan().CopyTo(destination[(_directoryLength + (_separator ? 1 : 0))..]);
		}

		private void WriteDirectory(Span<char> destination)
		{
			_root.AsSpan().CopyTo(destination);
			var suffix = destination[_root.Length..];
			if (_encoded)
			{
				FolderDirectory.AsSpan().CopyTo(suffix);
				suffix[FolderDirectory.Length] = Path.DirectorySeparatorChar;
				suffix[FolderDirectory.Length + 1] = 'f';
				WriteHex(suffix[(FolderDirectory.Length + 2)..]);
				return;
			}

			for (int i = 0; i < _levels; i++)
			{
				suffix[2 * i] = _id[i];
				suffix[2 * i + 1] = Path.DirectorySeparatorChar;
			}
			_id.AsSpan(_start + _levels, _count - _levels).CopyTo(suffix[(2 * _levels)..]);
		}

		private void WriteHex(Span<char> target)
		{
			const string hex = "0123456789ABCDEF";
			byte[] rented = null;
			Span<byte> bytes = _count <= 128 ? stackalloc byte[_count] : (rented = ArrayPool<byte>.Shared.Rent(_count));
			try
			{
				Encoding.UTF8.GetBytes(_id.AsSpan(), bytes);
				for (int i = 0; i < _count; i++)
				{
					target[i * 2] = hex[bytes[i] >> 4];
					target[i * 2 + 1] = hex[bytes[i] & 15];
				}
			}
			finally { if (rented != null) ArrayPool<byte>.Shared.Return(rented); }
		}

		internal bool Indexed(FileStorageVirtual files)
		{
			int length = Length;
			int capacity = checked(length + FileArchive.Extension.Length);
			char[] rented = null;
			Span<char> buffer = capacity <= StackLimit ? stackalloc char[capacity] : (rented = ArrayPool<char>.Shared.Rent(capacity));
			try
			{
				Write(buffer[..length]);
				if (files.Contains(buffer[..length])) return true;
				FileArchive.Extension.AsSpan().CopyTo(buffer[length..]);
				return files.Contains(buffer[..capacity]);
			}
			finally { if (rented != null) ArrayPool<char>.Shared.Return(rented); }
		}
	}
}
