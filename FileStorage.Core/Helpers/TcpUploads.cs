using FileStorage.Core.Contracts;
using FileStorage.Core.Interfaces;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FileStorage.Core.Helpers
{
	// Блоки одного соединения обрабатываются последовательно. Блокировки по пути
	// синхронизируют разные соединения, обычный SaveToFile и очистку TTL.
	internal sealed class TcpUploads
	{
		private const int MaxPending = 32;
		// Только один открытый файл на соединение и не более 16 на процесс.
		// При занятости всех мест остаётся обычное открытие на каждый блок.
		private static readonly SemaphoreSlim WriterSlots = new(16, 16);
		private volatile FileStream _writer;

		private void CloseWriter()
		{
			var writer = _writer;
			if (writer == null)
				return;
			_writer = null;
			try { writer.Dispose(); }
			finally { WriterSlots.Release(); }
		}
		private static readonly StringComparer Paths = OperatingSystem.IsWindows()
			? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		private static readonly object[] Locks = Enumerable.Range(0, 256).Select(_ => new object()).ToArray();
		private static readonly ConcurrentDictionary<string, TcpUploads> Owners = new(Paths);
		private readonly Dictionary<string, Part> _pending = new(Paths);
		private record struct Part(long Length, DateTime WriteTime, long Updated, bool Created)
		{
			internal bool Matches(string path)
			{
				var info = new FileInfo(path);
				return info.Exists && info.Length == Length && info.LastWriteTimeUtc == WriteTime;
			}
		}

		private static object Sync(string path) => Locks[Paths.GetHashCode(path) & 255];

		internal long? OldestUpdate
		{
			get
			{
				if (_pending.Count == 0)
					return null;
				long oldest = long.MaxValue;
				foreach (var part in _pending.Values)
					oldest = Math.Min(oldest, part.Updated);
				return oldest;
			}
		}

		internal static void Append(string temporary, SaveFileRequest request, IFileStorageVirtual files, Action commit)
		{
			var path = Path.GetFullPath(temporary);
			var session = request.Uploads;
			lock (Sync(path))
			{
				bool pending = Owners.TryGetValue(path, out var owner);
				if (pending && owner != session)
					throw new IOException("Upload is active on another connection");
				if (session != null && !pending && !request.Close && session._pending.Count >= MaxPending)
					throw new IOException("Too many unfinished uploads on this connection");

				var part = pending ? session._pending[path] : default;
				bool reuse = pending && Paths.Equals(session._writer?.Name, path);
				// На Windows FileShare.Read не допускает замены или записи до закрытия.
				if (pending && (!reuse || !OperatingSystem.IsWindows()) && !part.Matches(path))
				{
					session.Forget(path);
					if (reuse) session.CloseWriter();
					throw new IOException("Unfinished upload changed on disk");
				}

				// Не присваиваем существовавший до соединения временный файл.
				bool create = session != null && !pending && !File.Exists(path);
				bool opened = false;
				try
				{
					var bytes = request.Bytes ?? Array.Empty<byte>();
					if (create && !request.Close && bytes.Length >= 64 * 1024 &&
						session._writer == null && WriterSlots.Wait(0))
					{
						try
						{
							session._writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
							reuse = true;
						}
						catch
						{
							WriterSlots.Release();
							throw;
						}
					}

					long length;
					if (reuse)
					{
						opened = true;
						session._writer.Write(bytes, 0, bytes.Length);
						length = session._writer.Position;
						if (request.Close)
							session.CloseWriter();
					}
					else
					{
						using var output = create ? File.Open(path, FileMode.CreateNew, FileAccess.Write) : StreamHelper.OpenAppend(path);
						opened = true;
						output.Write(bytes, 0, bytes.Length);
						length = output.Position;
					}
					if (request.Close)
					{
						commit();
						session?.Forget(path);
					}
					else if (session != null)
					{
						session._pending[path] = new Part(length, reuse && OperatingSystem.IsWindows() ? default : File.GetLastWriteTimeUtc(path), Environment.TickCount64, create || part.Created);
						Owners[path] = session;
					}
				}
				catch
				{
					if (opened)
					{
						session?.Forget(path);
						if (reuse) session.CloseWriter();
						if (session == null || create || part.Created)
							files.Delete(temporary);
					}
					throw;
				}
			}
		}

		private void Forget(string path)
		{
			if (_pending.Remove(path))
				Owners.TryRemove(path, out _);
		}

		internal void Abort(ILocalLogger logger)
		{
			foreach (var pair in _pending)
			{
				lock (Sync(pair.Key))
				{
					try
					{
						bool held = Paths.Equals(_writer?.Name, pair.Key);
						bool owned = pair.Value.Created && ((held && OperatingSystem.IsWindows()) || pair.Value.Matches(pair.Key));
						if (held)
							CloseWriter();
						if (owned)
							File.Delete(pair.Key);
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						logger?.Error("Cannot remove unfinished TCP upload", ex);
					}
					finally { Owners.TryRemove(pair.Key, out _); }
				}
			}
			_pending.Clear();
			CloseWriter();
		}

		internal static void DeleteTemp(string temporary, IFileStorageVirtual files)
		{
			var path = Path.GetFullPath(temporary);
			lock (Sync(path))
			{
				// Сохраняем запись о части до следующего блока, чтобы он
				// не мог завершить отменённую загрузку без её начала.
				if (Owners.TryGetValue(path, out var owner) && Paths.Equals(owner._writer?.Name, path))
					owner.CloseWriter();
				files.Delete(temporary);
			}
		}

		internal static void DeleteExpired(string temporary, DateTime cutoff, IFileStorageVirtual files)
		{
			var path = Path.GetFullPath(temporary);
			lock (Sync(path))
			{
				if (Owners.ContainsKey(path))
					return;
				var info = new FileInfo(path);
				if (info.Exists && info.LastWriteTimeUtc < cutoff && info.CreationTimeUtc < cutoff)
					files.Delete(temporary);
			}
		}
	}
}
