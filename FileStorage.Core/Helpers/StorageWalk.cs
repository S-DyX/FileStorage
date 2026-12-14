using FileStorage.Core.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;

namespace FileStorage.Core.Helpers
{
	internal readonly record struct DiskEntry(string Path, bool Directory, DateTime Created, DateTime Modified, long Length);

	internal static class StorageWalk
	{
		private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		private static readonly EnumerationOptions Options = new()
		{
			AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
		};

		// Обход в глубину. Число открытых перечислителей зависит от глубины, а не от ширины дерева.
		internal static IEnumerable<DiskEntry> Files(string directory, bool metadata = false,
			DateTime? expired = null, bool root = true)
		{
			bool Include(ref FileSystemEntry entry)
			{
				if (entry.IsDirectory)
					return expired.HasValue || !root || !entry.FileName.Equals("Log", Comparison);
				if (root && entry.FileName.Equals("depth.config", Comparison)) return false;
				if (!expired.HasValue) return !entry.FileName.EndsWith(".tmp", Comparison);
				return !entry.FileName.EndsWith(".log", Comparison)
					&& !(entry.FileName.Equals(FileStorageLog.SnapshotName, Comparison) && Path.GetFileName(directory).Equals("Log", Comparison))
					&& entry.LastWriteTimeUtc.UtcDateTime < expired.Value
					&& entry.CreationTimeUtc.UtcDateTime < expired.Value;
			}

			DiskEntry Read(ref FileSystemEntry entry) => metadata && !entry.IsDirectory
				? new(entry.ToSpecifiedFullPath(), false, entry.CreationTimeUtc.UtcDateTime,
					entry.LastWriteTimeUtc.UtcDateTime, entry.Length)
				: new(entry.ToSpecifiedFullPath(), entry.IsDirectory, default, default, 0);

			IEnumerator<DiskEntry> iterator;
			try
			{
				iterator = new FileSystemEnumerable<DiskEntry>(directory, Read, Options)
					{ ShouldIncludePredicate = Include }.GetEnumerator();
			}
			catch (DirectoryNotFoundException) { yield break; }

			using (iterator)
			{
				while (iterator.MoveNext())
				{
					var entry = iterator.Current;
					if (!entry.Directory) yield return entry;
					else
						foreach (var child in Files(entry.Path, metadata, expired, false))
							yield return child;
				}
			}
		}
	}
}
