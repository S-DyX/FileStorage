using FileStorage.Core.Interfaces;
using FileStorage.Core.Helpers;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core
{
	/// <summary>
	/// Virtual file storage directory,reduces the number of disk accesses
	/// </summary>
	public interface IFileStorageVirtual
	{
		/// <summary>
		/// if file not found
		/// </summary>
		/// <param name="fileName"></param>
		void Release(string fileName);
		/// <summary>
		/// Is file exists
		/// </summary>
		/// <param name="fileName"></param>
		/// <returns></returns>
		bool Exists(string fileName);

		/// <summary>
		/// Move file from->to
		/// </summary>
		/// <param name="from"></param>
		/// <param name="to"></param>
		void Move(string from, string to);

		/// <summary>
		/// Delete file
		/// </summary>
		/// <param name="fileName"></param>
		void Delete(string fileName);

		/// <summary>
		/// Add new file
		/// </summary>
		/// <param name="fileName"></param>
		void Add(string fileName);

		/// <summary>
		/// return count of files
		/// </summary>
		/// <returns></returns>
		long GetCount();

		/// <summary>
		/// Get files by offset 
		/// </summary>
		/// <param name="offset"></param>
		/// <param name="count"></param>
		/// <returns></returns>
		IEnumerable<string> GetFileNames(int offset, int count);
		/// <summary>
		/// Add directory
		/// </summary>
		/// <param name="directory"></param>
		/// <param name="createDirectory"></param>
		void AddDirectory(string directory, bool createDirectory);
		/// <summary>
		/// Delete directory
		/// </summary>
		/// <param name="directory"></param>
		void DeleteDirectory(string directory);
		/// <summary>
		/// Count 
		/// </summary>
		/// <param name="rootDirectory"></param>
		/// <returns></returns>
		long GetCount(string rootDirectory);

		/// <summary>
		/// Drop files
		/// </summary>
		void Drop();

		/// <summary>
		/// Убрать из кеша все файлы и каталоги, путь которых начинается с directory (файлы на диске не трогаются)
		/// </summary>
		/// <param name="directory"></param>
		void ReleaseDirectory(string directory);

	}

	/// <summary>
	/// <see cref="IFileStorageVirtual"/>
	/// </summary>
	public sealed partial class FileStorageVirtual : IFileStorageVirtual
	{
		private readonly CompactIndex<byte> _files;
		private readonly object _sync = new object();

		/// <summary>
		/// Ctor
		/// </summary>
		public FileStorageVirtual(int capacity = 20000)
		{
			_files = new CompactIndex<byte>(capacity, paths: true);
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.Exists(string)"/>
		/// </summary>
		/// <param name="fileName"></param>
		/// <returns></returns>
		public bool Exists(string fileName) => Contains(fileName) || Probe(fileName);

		internal bool ProbeStored(string path) => Probe(path) || Probe(FileArchive.GetArchiveName(path));

		private bool Probe(string fileName)
		{
			// A concurrent delete must not finish between the disk check and Add.
			using var guard = PathLocks.Physical.Enter(fileName);
			if (!File.Exists(fileName)) return false;
			Add(fileName);
			return true;
		}

		internal bool Contains(ReadOnlySpan<char> path)
		{
			lock (_sync) return IndexFor(path).Find(path) >= 0;
		}

		// Read existence and length from one metadata snapshot on a cold lookup.
		// Never retain lengths across replacement or external modification.
		private long? PlainLength(string path)
		{
			if (Contains(path)) return new FileInfo(path).Length;
			using var guard = PathLocks.Physical.Enter(path);
			var info = new FileInfo(path);
			if (!info.Exists) return null;
			Add(path);
			return info.Length;
		}

		internal static long Size(IFileStorageVirtual files, string path, ILocalLogger logger)
		{
			try
			{
				if (files is FileStorageVirtual local)
				{
					if (local.PlainLength(path) is long length) return length;
				}
				else if (files.Exists(path))
					return new FileInfo(path).Length;

				var archive = FileArchive.GetArchiveName(path);
				if (files.Exists(archive)) return Math.Max(0, FileArchive.GetLength(archive));
			}
			catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
			{
				logger?.Error($"{path};{e.Message}", e);
				ReleaseMissing(files, path);
				ReleaseMissing(files, FileArchive.GetArchiveName(path));
			}
			return 0;
		}

		private static void ReleaseMissing(IFileStorageVirtual files, string path)
		{
			if (files is not FileStorageVirtual)
			{
				files.Release(path);
				return;
			}
			using var guard = PathLocks.Physical.Enter(path);
			if (!File.Exists(path)) files.Release(path);
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.Move(string, string)"/>
		/// </summary>
		/// <param name="from">file name</param>
		/// <param name="to">file name</param>
		public void Move(string @from, string to) => MoveStaged(@from, to, null);

		internal void MoveStaged(string @from, string to, FileStream writer)
		{
			using var guard = PathLocks.Physical.EnterBoth(@from, to);
			var move = PublicationMetrics.Start(PublicationMetrics.Move);
			if (writer != null && TryMoveHandle(@from, to, writer.SafeFileHandle, writer, move)) return;
			for (int attempt = 0; ; attempt++)
			{
				try { Rename(@from, to); break; }
				catch (Exception ex) when (WindowsRename.Retry(ex, attempt))
				{
					PublicationMetrics.Count(PublicationMetrics.Retries);
					Thread.Sleep(2 << attempt);
				}
			}
			Moved(@from, to, move);
		}

		private static void Rename(string source, string target)
		{
			try { File.Move(source, target, true); }
			catch (DirectoryNotFoundException) when (File.Exists(source) && !Directory.Exists(Path.GetDirectoryName(target)))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target)));
				File.Move(source, target, true);
			}
		}

		private bool TryMoveHandle(string source, string target, SafeFileHandle handle, FileStream writer, long move)
		{
			bool renamed = WindowsRename.Rename(handle, target);
			// Close before updating the index or falling back to File.Move.
			if (writer != null) writer.Dispose();
			else handle.Dispose();
			if (!renamed) return false;
			Moved(source, target, move);
			PublicationMetrics.Count(PublicationMetrics.HandleMoves);
			return true;
		}

		internal async ValueTask MoveAsync(string source, string target, SafeFileHandle handle, CancellationToken token, FileStream writer)
		{
			var move = PublicationMetrics.Start(PublicationMetrics.Move);
			using var guard = await PathLocks.Physical.EnterAsync(target, token).ConfigureAwait(false);
			handle ??= writer?.SafeFileHandle;
			if (handle != null && TryMoveHandle(source, target, handle, writer, move)) return;
			for (int attempt = 0; ; attempt++)
			{
				token.ThrowIfCancellationRequested();
				try { Rename(source, target); break; }
				catch (Exception ex) when (WindowsRename.Retry(ex, attempt))
				{
					PublicationMetrics.Count(PublicationMetrics.Retries);
					await Task.Delay(2 << attempt, token).ConfigureAwait(false);
				}
			}
			Moved(source, target, move);
		}

		private void Moved(string @from, string to, long move)
		{
			var moved = move == 0 ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
			var index = PublicationMetrics.Start(PublicationMetrics.Index);
			// После Move старое имя уже свободно и может принадлежать новой загрузке.
			lock (_sync)
			{
				Change(@from, false);
				Change(to, true);
			}
			PublicationMetrics.Record(PublicationMetrics.Index, index);
			PublicationMetrics.Record(PublicationMetrics.Move, move, moved);
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.Add(string)"/>
		/// </summary>
		/// <param name="fileName"></param>
		public void Add(string fileName)
		{
			lock (_sync)
			{
				Change(fileName, true);
			}
		}
		/// <summary>
		/// <see cref="IFileStorageVirtual.Release(string)"/>
		/// </summary>
		/// <param name="fileName"></param>
		public void Release(string fileName)
		{
			lock (_sync)
			{
				Change(fileName, false);
			}
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.Delete(string)"/>
		/// </summary>
		/// <param name="fileName"></param>
		public void Delete(string fileName)
		{
			using var guard = PathLocks.Physical.Enter(fileName);
			// File.Delete already ignores a missing file. Never evict on a failed delete.
			try { File.Delete(fileName); }
			catch (DirectoryNotFoundException) { }
			Release(fileName);
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.GetCount()"/>
		/// </summary>
		/// <returns></returns>
		public long GetCount()
		{
			lock (_sync)
			{
				return _files.Count + _roots.Values.Sum(root => (long)(root.Files?.Count ?? 0));
			}
		}

		/// <summary>
		///  <see cref="IFileStorageVirtual.GetFileNames(int, int)"/>
		/// </summary>
		/// <param name="offset"></param>
		/// <param name="count"></param>
		/// <returns></returns>
		public IEnumerable<string> GetFileNames(int offset, int count)
		{
			lock (_sync)
			{
				offset = Math.Max(0, offset);
				var result = new List<string>();
				foreach (var files in _roots.Values.Select(r => r.Files).Prepend(_files))
				{
					if (files == null) continue;
					if (result.Count >= count) break;
					for (int i = offset; i < files.Count && result.Count < count; i++)
						result.Add(files[i].Key.ToString());
					offset = Math.Max(0, offset - files.Count);
				}
				return result;
			}
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.AddDirectory(string, bool)"/>
		/// </summary>
		/// <param name="directory"></param>
		/// <param name="createDirectory"></param>
		public void AddDirectory(string directory, bool createDirectory)
		{
			// Каталоги больше не запоминаются: этот кеш никто не читал, а запись в него шла
			// при каждом обращении к файлу. CreateDirectory ничего не делает, если каталог уже есть.
			if (createDirectory)
			{
				Directory.CreateDirectory(directory);
			}
		}
		// После удаления одного файла нельзя вызывать DeleteDirectory: между
		// проверкой и удалением в каталоге могла начаться другая загрузка.
		internal static void TryRemoveEmptyDirectory(string directory)
		{
			try
			{
				if (!Directory.EnumerateFileSystemEntries(directory).Any())
					Directory.Delete(directory, recursive: false);
			}
			catch (IOException) { /* Уже удалён, занят или перестал быть пустым. */ }
			catch (UnauthorizedAccessException) { /* Очистка необязательна. */ }
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.DeleteDirectory(string)"/>
		/// </summary>
		/// <param name="directory"></param>
		public void DeleteDirectory(string directory)
		{
			if (!Directory.Exists(directory)) return;
			try
			{
				foreach (var file in Directory.EnumerateFiles(directory))
				{
					using var guard = PathLocks.Logical.Enter(FileArchive.GetStoredName(file));
					Delete(file);
				}
				TryRemoveEmptyDirectory(directory);
			}
			catch (DirectoryNotFoundException) { }
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.GetCount(string)"/>
		/// </summary>
		/// <param name="rootDirectory"></param>
		/// <returns></returns>
		public long GetCount(string rootDirectory) => ReadRoot(rootDirectory, 0, 0, null);

		public void Drop()
		{
			lock (_sync)
			{
				_roots.Clear();
				_lastRoot = null;
				_files.Clear();
			}
		}

		public void ReleaseDirectory(string directory)
		{
			lock (_sync)
			{
				_files.RemovePrefix(directory);
				foreach (var root in _roots.Values.ToArray())
				{
					if (root.Path.StartsWith(directory, PathComparison) ||
						((root.Files == null || root.Changes != null) && directory.StartsWith(root.Path, PathComparison)))
						_roots.Remove(root.Path);
					else
						root.Files?.RemovePrefix(directory);
				}
				_lastRoot = null;
			}
		}
	}
}
