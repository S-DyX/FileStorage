using FileStorage.Core.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FileStorage.Core
{
	public sealed partial class FileStorageVirtual
	{
		private static readonly StringComparison PathComparison =
			OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

		private sealed class Root
		{
			internal readonly string Path;
			internal CompactIndex<byte> Files;
			// Только изменения во время первого обхода. После публикации словарь освобождается.
			internal Dictionary<string, bool> Changes;
			internal Root(string path) => Path = path;
		}

		private readonly Dictionary<string, Root> _roots = new(OperatingSystem.IsWindows()
			? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		private Root _lastRoot;

		private static readonly string LogPrefix = "Log" + Path.DirectorySeparatorChar;

		private static bool DataFile(string root, ReadOnlySpan<char> path)
		{
			var relative = path[root.Length..];
			return !relative.Equals("depth.config", PathComparison)
				&& !relative.StartsWith(LogPrefix, PathComparison)
				&& !relative.EndsWith(".tmp", PathComparison);
		}

		// Под _sync. Пути не дублируются в общем кеше и индексе корня.
		private Root FindRoot(ReadOnlySpan<char> path)
		{
			if (_lastRoot != null && path.StartsWith(_lastRoot.Path, PathComparison))
				return _lastRoot;
			foreach (var root in _roots.Values)
				if (path.StartsWith(root.Path, PathComparison))
					return _lastRoot = root;
			return null;
		}

		private CompactIndex<byte> IndexFor(ReadOnlySpan<char> path)
		{
			var root = FindRoot(path);
			return root?.Files != null && DataFile(root.Path, path) ? root.Files : _files;
		}

		private void Change(string path, bool add)
		{
			var root = FindRoot(path);
			var files = _files;
			if (root != null && DataFile(root.Path, path))
			{
				if (root.Changes != null) root.Changes[path] = add;
				files = root.Files ?? _files;
			}
			if (add) files.GetOrAdd(path, out _);
			else files.Remove(path);
		}

		internal static IEnumerable<string> DataFiles(string root)
		{
			if (!Directory.Exists(root)) yield break;
			var options = new EnumerationOptions
			{
				RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
			};
			foreach (var file in Directory.EnumerateFiles(root, "*", options))
				if (DataFile(root, file)) yield return file;
		}

		internal static long Count(IFileStorageVirtual files, string root) =>
			files is FileStorageVirtual index ? index.GetCount(root) : DataFiles(root).LongCount();

		internal static List<string> Ids(IFileStorageVirtual files, string root, long offset, int count)
		{
			if (offset >= int.MaxValue || count <= 0) return new List<string>();
			int start = (int)Math.Max(0, offset);
			var paths = new List<string>();
			if (files is FileStorageVirtual index)
			{
				bool stale;
				do
				{
					paths.Clear();
					index.ReadRoot(root, start, count, paths);
					stale = false;
					foreach (var path in paths)
					{
						if (File.Exists(path)) continue;
						// Между выборкой и проверкой путь мог быть опубликован повторно.
						using var guard = PathLocks.Physical.Enter(path);
						if (File.Exists(path)) continue;
						index.Release(path);
						stale = true;
					}
				} while (stale);
			}
			else
				paths.AddRange(DataFiles(root).Skip(start).Take(count));
			for (int i = 0; i < paths.Count; i++)
				paths[i] = FileArchive.GetStoredName(Path.GetFileName(paths[i]));
			return paths;
		}

		private long ReadRoot(string directory, int start, int count, List<string> page)
		{
			var path = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
			while (true)
			{
				Root root;
				lock (_sync)
				{
					if (!_roots.TryGetValue(path, out root))
						_roots.Add(path, root = new Root(path));
				}

				// Один обход на корень. Запись и обращения к другим корням не ждут диск.
				lock (root)
				{
					if (root.Files == null)
					{
						lock (_sync) root.Changes = new Dictionary<string, bool>();
						var loaded = new CompactIndex<byte>(0, paths: true);
						try
						{
							foreach (var file in DataFiles(path)) loaded.GetOrAdd(file, out _);
							lock (_sync)
							{
								if (!_roots.TryGetValue(path, out var current) || current != root) continue;
								foreach (var change in root.Changes)
								{
									if (change.Value) loaded.GetOrAdd(change.Key, out _);
									else loaded.Remove(change.Key);
								}
								_files.RemovePrefix(path);
								root.Files = loaded;
							}
						}
						finally { lock (_sync) root.Changes = null; }
					}
					lock (_sync)
					{
						if (!_roots.TryGetValue(path, out var current) || current != root) continue;
						var files = root.Files;
						for (int i = start; i < files.Count && page != null && page.Count < count; i++)
							page.Add(files[i].Key.ToString());
						return files.Count;
					}
				}
			}
		}
	}
}
