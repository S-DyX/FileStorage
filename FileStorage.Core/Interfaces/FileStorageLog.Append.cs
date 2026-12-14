using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FileStorage.Core.Interfaces
{
	public partial class FileStorageLog
	{
		// Только непрерывная цепочка собственных дописываний позволяет избежать
		// повторного хеширования префикса. При сбое или внешней записи проверяем SHA-256.
		private sealed record AppendRange(string Path, long Start, long Before, long End, long After);
		private AppendRange _append;
		private bool _appendDirty;
		private bool? _trackRange;

		private static AppendRange ReadRange(string path)
		{
			const int size = 4 * sizeof(long);
			try
			{
				if (!File.Exists(path + ".append")) return null;
				using var stream = File.OpenRead(path + ".append");
				if (stream.Length != size + DigestBytes) return null;
				using var reader = new BinaryReader(stream);
				var data = reader.ReadBytes(size);
				if (data.Length != size || !SHA256.HashData(data).AsSpan().SequenceEqual(reader.ReadBytes(DigestBytes)))
					return null;
				var values = MemoryMarshal.Cast<byte, long>(data.AsSpan());
				return new AppendRange(path, values[0], values[1], values[2], values[3]);
			}
			catch (Exception ex) when (CacheError(ex)) { return null; }
		}

		private long BeforeAppend(string path)
		{
			try
			{
				if (!(_trackRange ??= File.Exists(SnapshotPath))) return 0;
				return File.GetLastWriteTimeUtc(path).Ticks;
			}
			catch (Exception ex) when (CacheError(ex)) { return 0; }
		}

		private void TrackAppend(string path, long start, long before, long end)
		{
			try
			{
				var prior = _append ?? ReadRange(path);
				long after = File.GetLastWriteTimeUtc(path).Ticks;
				_append = prior != null && prior.Path == path && prior.End == start && prior.After == before
					? prior with { End = end, After = after }
					: new AppendRange(path, start, before, end, after);
				_appendDirty = true;
			}
			catch (Exception ex) when (CacheError(ex)) { _append = null; }
		}

		private void SaveRange()
		{
			var range = _append;
			if (!_appendDirty || range == null) return;
			var temporary = range.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				Span<long> fields = stackalloc long[] { range.Start, range.Before, range.End, range.After };
				var bytes = MemoryMarshal.AsBytes(fields);
				using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
					stream.Write(bytes);
					stream.Write(SHA256.HashData(bytes));
				}
				File.Move(temporary, range.Path + ".append", overwrite: true);
				_appendDirty = false;
			}
			catch (Exception ex) when (CacheError(ex)) { }
			finally
			{
				try { File.Delete(temporary); }
				catch (Exception ex) when (CacheError(ex)) { }
			}
		}
	}
}
