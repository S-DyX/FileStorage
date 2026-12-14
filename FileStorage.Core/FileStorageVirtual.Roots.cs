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
			// Только изменения во время обхода. После публикации словарь освобождается.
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

		private static IEnumerable<string> DataFiles(string root) =>
			StorageWalk.Files(root).Select(entry => entry.Path);

		internal static void Refresh(IFileStorageVirtual files, string root, Action<DiskEntry> visit)
		{
			if (files is FileStorageVirtual index)
				index.ReadRoot(root, 0, 0, null, visit);
			else
				foreach (var entry in StorageWalk.Files(root, metadata: true))
				{
					visit(entry);
					files.Add(entry.Path);
				}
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

		private long ReadRoot(string directory, int start, int count, List<string> page, Action<DiskEntry> visit = null)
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
					if (root.Files == null || visit != null)
					{
						bool warm = root.Files != null;
						byte mark = warm ? (byte)1 : (byte)0;
						var loaded = root.Files ?? new CompactIndex<byte>(0, paths: true);
						lock (_sync) root.Changes = new Dictionary<string, bool>();
						try
						{
							foreach (var entry in StorageWalk.Files(path, metadata: visit != null))
							{
								if (visit == null)
								{
									loaded.GetOrAdd(entry.Path, out _);
									continue;
								}
								using var guard = PathLocks.Logical.Enter(FileArchive.GetStoredName(entry.Path));
								lock (_sync)
								{
									if (root.Changes.ContainsKey(entry.Path)) continue;
									loaded.GetOrAdd(entry.Path, out _).Value = mark;
								}
								visit(entry);
							}
							lock (_sync)
							{
								if (!_roots.TryGetValue(path, out var current) || current != root) continue;
								foreach (var change in root.Changes)
								{
									if (change.Value) loaded.GetOrAdd(change.Key, out _).Value = mark;
									else loaded.Remove(change.Key);
								}
								// Метка в существующей записи заменяет второй индекс при повторном обходе.
								if (warm)
									for (int i = loaded.Count - 1; i >= 0; i--)
										if (loaded[i].Value == 0) loaded.RemoveAt(i);
								if (!warm) _files.RemovePrefix(path);
								root.Files = loaded;
							}
						}
						finally
						{
							lock (_sync)
							{
								if (warm)
									for (int i = 0; i < loaded.Count; i++) loaded[i].Value = 0;
								root.Changes = null;
							}
						}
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
