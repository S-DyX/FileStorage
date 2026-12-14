using System;
using System.IO;

namespace FileStorage.Core.Helpers
{
	// Отрицательный ответ исключает заведомо отсутствующее имя на момент обхода.
	// Совпадение хеша никогда не разрешает удаление: остаются проверки журнала,
	// папки, полного пути и наличия файла под блокировкой.
	internal sealed class TtlFileFilter
	{
		internal const int Threshold = 32768;
		private readonly uint[] _bits = new uint[1 << 18]; // 1 МиБ на проход

		internal TtlFileFilter(string root)
		{
			foreach (var entry in StorageWalk.Files(root))
			{
				var name = Path.GetFileName(entry.Path.AsSpan());
				if (name.EndsWith(FileArchive.Extension, StringComparison.OrdinalIgnoreCase))
					name = name.Slice(0, name.Length - FileArchive.Extension.Length);
				if (name.Length != 40) continue;
				int hash = string.GetHashCode(name, StringComparison.OrdinalIgnoreCase);
				_bits[(hash >> 5) & (_bits.Length - 1)] |= 1u << (hash & 31);
			}
		}

		internal bool MayExist(in CompactKey key)
		{
			Span<char> id = stackalloc char[40];
			if (!key.TryWriteId(id)) return true;
			int hash = string.GetHashCode(id, StringComparison.OrdinalIgnoreCase);
			return (_bits[(hash >> 5) & (_bits.Length - 1)] & (1u << (hash & 31))) != 0;
		}
	}
}
