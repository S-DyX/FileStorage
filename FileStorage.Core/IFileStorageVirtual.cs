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
	public sealed class FileStorageVirtual : IFileStorageVirtual
	{
		// Все известные файлы: служит и проверкой «файл существует», и источником для GetCount/GetFileNames.
		// Раньше в Core каждый файл дополнительно лежал в MemoryCache (сотни байт на запись), а все каталоги —
		// в отдельном кеше, который ни для чего не использовался.
		private readonly CompactIndex<byte> _files;
		// корни хранилищ, уже обойдённые при подсчёте файлов (GetCount(rootDirectory))
		private readonly HashSet<string> _countedDirectories = new HashSet<string>();
		private readonly object _syncDirectory = new object();
		private readonly object _sync = new object();
		private static readonly int MaxIoParallelism = Math.Max(2, Math.Min(Environment.ProcessorCount, 8));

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
		public bool Exists(string fileName)
		{
			var key = GetKey(fileName);
			lock (_sync)
			{
				if (_files.Find(key) >= 0)
					return true;
			}

			var exists = File.Exists(key) || (key != fileName && File.Exists(fileName));
			if (exists)
				Add(key);
			return exists;
		}
		/// <summary>
		/// <see cref="IFileStorageVirtual.Move(string, string)"/>
		/// </summary>
		/// <param name="from">file name</param>
		/// <param name="to">file name</param>
		public void Move(string @from, string to) => MoveStaged(@from, to, null);

		internal void MoveStaged(string @from, string to, FileStream writer)
		{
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
			token.ThrowIfCancellationRequested();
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
				_files.Remove(GetKey(@from));
				_files.GetOrAdd(GetKey(to), out _);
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
				_files.GetOrAdd(GetKey(fileName), out _);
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
				_files.Remove(GetKey(fileName));
			}
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.Delete(string)"/>
		/// </summary>
		/// <param name="fileName"></param>
		public void Delete(string fileName)
		{
			lock (_sync)
			{
				var key = GetKey(fileName);
				if (File.Exists(key))
					File.Delete(key);
				else if (key != fileName && File.Exists(fileName))
					File.Delete(fileName);
				_files.Remove(key);
			}
		}

		private static string GetKey(string fileName)
		{
			//return fileName.ToLower();
			return fileName;
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.GetCount()"/>
		/// </summary>
		/// <returns></returns>
		public long GetCount()
		{
			lock (_sync)
			{
				return _files.Count;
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
				int length = Math.Max(0, Math.Min(count, _files.Count - offset));
				var result = new List<string>(length);
				for (int i = 0; i < length; i++)
					result.Add(_files[offset + i].Key.ToString());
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
			lock (_syncDirectory)
			{
				if (Directory.Exists(directory))
				{
					foreach (var file in Directory.GetFiles(directory))
					{
						Delete(file);
					}
					// Подкаталоги не трогаем: каталог удаляем, только если он опустел.
					if (!Directory.EnumerateFileSystemEntries(directory).Any())
					{
						Directory.Delete(directory);
					}
				}
				_countedDirectories.Remove(directory);
			}
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.GetCount(string)"/>
		/// </summary>
		/// <param name="rootDirectory"></param>
		/// <returns></returns>
		public long GetCount(string rootDirectory)
		{
			bool counted;
			lock (_syncDirectory)
			{
				counted = _countedDirectories.Contains(rootDirectory);
			}
			if (!counted && Directory.Exists(rootDirectory))
			{
				CountFiles(Directory.GetDirectories(rootDirectory));
				lock (_syncDirectory)
				{
					_countedDirectories.Add(rootDirectory);
				}
			}
			return GetCount();
		}

		public void Drop()
		{
			// блокировки берём по очереди, а не вложенно: DeleteDirectory берёт их в обратном порядке
			lock (_syncDirectory)
			{
				_countedDirectories.Clear();
			}
			lock (_sync)
			{
				_files.Clear();
			}
		}

		/// <summary>
		/// <see cref="IFileStorageVirtual.ReleaseDirectory(string)"/>
		/// </summary>
		/// <param name="directory"></param>
		public void ReleaseDirectory(string directory)
		{
			lock (_sync)
			{
				_files.RemovePrefix(directory);
			}
			lock (_syncDirectory)
			{
				_countedDirectories.RemoveWhere(d => d.StartsWith(directory, StringComparison.Ordinal));
			}
		}

		private void CountFiles(string[] directories)
		{
			// Параллельно обходим только каталоги верхнего уровня, а внутри — последовательно.
			// Раньше вложенные Parallel.ForEach с рекурсией перегружали пул потоков дисковыми операциями.
			// Повторно добавленный файл не дублируется: список хранит каждый путь один раз.
			Parallel.ForEach(directories, new ParallelOptions { MaxDegreeOfParallelism = MaxIoParallelism }, dir => CountDirectory(dir));
		}

		private void CountDirectory(string dir)
		{
			var subDirectories = Directory.GetDirectories(dir);
			if (subDirectories.Length > 0)
			{
				foreach (var subDirectory in subDirectories)
				{
					CountDirectory(subDirectory);
				}
				return;
			}

			foreach (var fileName in Directory.EnumerateFiles(dir))
			{
				if (fileName.EndsWith(".tmp"))
				{
					Delete(fileName);
				}
				else if (fileName.EndsWith(".log") || fileName.EndsWith(".old"))
				{
					// файлы журнала и его архивы не являются файлами хранилища
				}
				else
				{
					Add(fileName);
				}
			}
		}
	}
}
