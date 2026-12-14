using FileStorage.Core.Contracts;
using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Helpers
{
	// Между командами сохраняем только первые 8 байт и результат определения формата.
	internal readonly record struct UploadHeader(ulong? Prefix, string Extension, bool Compared = false)
	{
		// Borrowed until publication completes. Never set on pending blocks.
		internal FileStream Writer { get; init; }
		internal SafeFileHandle Handle { get; init; }
		internal ReadOnlyMemory<byte> StagedBytes { get; init; }
	}

	// Блоки одного соединения обрабатываются последовательно. Блокировки по пути
	// синхронизируют разные соединения, обычный SaveToFile и очистку TTL.
	internal sealed class TcpUploads
	{
		private const int MaxPending = 32;
		// Только один открытый файл на соединение и не более 16 на процесс.
		// При занятости всех мест остаётся обычное открытие на каждый блок.
		private static readonly SemaphoreSlim WriterSlots = new(16, 16);
		private volatile FileStream _writer;
		// FileStream created from a native handle has no usable Name.
		private string _writerPath;
		private bool _renameWriter;

		private void CloseWriter()
		{
			var writer = _writer;
			if (writer == null)
				return;
			_writer = null;
			_writerPath = null;
			_renameWriter = false;
			try { writer.Dispose(); }
			finally { WriterSlots.Release(); }
		}
		private static readonly StringComparer Paths = OperatingSystem.IsWindows()
			? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
		private static readonly ConcurrentDictionary<string, TcpUploads> Owners = new(Paths);
		private readonly Dictionary<string, Part> _pending = new(Paths);
		private record struct Part(long Length, DateTime WriteTime, long Updated, bool Created, UploadHeader Header)
		{
			internal bool Matches(string path)
			{
				var info = new FileInfo(path);
				return info.Exists && info.Length == Length && info.LastWriteTimeUtc == WriteTime;
			}
		}

		private static SemaphoreSlim Sync(string path) => Locks[Paths.GetHashCode(path) & 255];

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

		// Синхронный SaveToFile выполняется целиком на вызывающем потоке.
		internal static void Append(string temporary, SaveFileRequest request, IFileStorageVirtual files, Action commit) =>
			AppendCore(null, temporary, request, files, commit, null, null, default).GetAwaiter().GetResult();

		internal static ValueTask AppendAsync(string target, string temporary, SaveFileRequest request, IFileStorageVirtual files,
			FileCompressionSettings compression, Func<UploadHeader, ValueTask> commit, CancellationToken token) =>
			AppendCore(target, temporary, request, files, null, commit, compression, token);

		// Share the append lock with savebytes. A verified final block can be moved
		// directly unless a previous request left a prefix for this session.
		internal static async Task PublishArrayAsync(string temporary, string verified, UploadHeader header,
			Func<string, UploadHeader, Task> publish, CancellationToken token)
		{
			var path = Path.GetFullPath(temporary);
			var gate = Sync(path);
			await gate.WaitAsync(token).ConfigureAwait(false);
			try
			{
				if (Owners.ContainsKey(path)) throw new IOException("Upload is active on another connection");
				if (!File.Exists(path))
				{
					await publish(verified, header).ConfigureAwait(false);
					return;
				}

				header.Writer?.Dispose();
				long original = new FileInfo(path).Length;
				try
				{
					await using (var input = new FileStream(verified, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true))
					await using (var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None, 1, true))
						await input.CopyToAsync(output, 65536, token).ConfigureAwait(false);
					File.Delete(verified);
					await publish(path, default).ConfigureAwait(false);
				}
				catch
				{
					RestorePrefix(path, original);
					throw;
				}
				finally { FileArchive.TryDelete(path + FileArchive.Extension + ".tmp"); }
			}
			finally { gate.Release(); }
		}

		private static void RestorePrefix(string path, long original)
		{
			if (!File.Exists(path)) return;
			using var rollback = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
			rollback.SetLength(original);
		}

		private static async ValueTask AppendCore(string target, string temporary, SaveFileRequest request, IFileStorageVirtual files,
			Action commit, Func<UploadHeader, ValueTask> commitAsync, FileCompressionSettings compression, CancellationToken token)
		{
			var path = Path.GetFullPath(temporary);
			var session = request.Uploads;
			var gate = Sync(path);
			bool asyncIO = commitAsync != null;
			if (asyncIO) await gate.WaitAsync(token).ConfigureAwait(false);
			else gate.Wait();
			try
			{
				bool pending = Owners.TryGetValue(path, out var owner);
				if (pending && owner != session)
					throw new IOException("Upload is active on another connection");
				if (session != null && !pending && !request.Close && session._pending.Count >= MaxPending)
					throw new IOException("Too many unfinished uploads on this connection");

				var part = pending ? session._pending[path] : default;
				bool reuse = pending && Paths.Equals(session._writerPath, path);
				// На Windows FileShare.Read не допускает замены или записи до закрытия.
				if (pending && (!reuse || !OperatingSystem.IsWindows()) && !part.Matches(path))
				{
					session.Forget(path);
					if (reuse) session.CloseWriter();
					throw new IOException("Unfinished upload changed on disk");
				}

				// Не присваиваем существовавший до соединения временный файл.
				// HTTP supplies the entire final block without a TCP owner.
				bool buffered = asyncIO && session == null && request.Close;
				bool create = (session != null || buffered) && !pending && !File.Exists(path);
				long original = 0;
				bool opened = false;
				try
				{
					var data = request.Bytes ?? Array.Empty<byte>();
					ReadOnlyMemory<byte> bytes = data.AsMemory(0, request.BufferCount ?? data.Length);
					var header = part.Header;
					if (create && asyncIO)
					{
						var existing = request.Close ? new FileInfo(target) : null;
						if (existing != null && await AsyncDisk.SameBytesAsync(existing, bytes, token).ConfigureAwait(false))
						{
							files.Add(target);
							return;
						}
						// Остальные блоки используют каталог уже открытой загрузки.
						if (existing?.Exists != true || files is not FileStorageVirtual)
							files.AddDirectory(Path.GetDirectoryName(path), true);
						header = new UploadHeader(bytes.Length >= 8 ? BitConverter.ToUInt64(bytes.Span) : null,
							FileSignatureDetector.PrefixExtension(bytes.Span, request.Close), request.Close);
						if (request.Close && WindowsRename.Eligible(files, compression, bytes.Length, header.Extension))
						{
							using var handle = WindowsRename.TryCreate(path, target);
							if (handle != null)
							{
								opened = true;
								await RandomAccess.WriteAsync(handle, bytes, 0, token).ConfigureAwait(false);
								await commitAsync(header with { Handle = handle, StagedBytes = bytes }).ConfigureAwait(false);
								return;
							}
						}
						if (buffered) header = header with { StagedBytes = bytes };
					}
					if (create && !request.Close && bytes.Length >= 64 * 1024 &&
						session._writer == null && WriterSlots.Wait(0))
					{
						try
						{
							var native = asyncIO && files is FileStorageVirtual ? WindowsRename.TryOpenWriter(path) : null;
							session._writer = native ?? CreatePart(path, FileShare.Read, asyncIO);
							session._writerPath = path;
							session._renameWriter = native != null;
							reuse = true;
						}
						catch
						{
							WriterSlots.Release();
							throw;
						}
					}

					// When no writer slot was available, reopen only the final owned block.
					await using var finalWriter = asyncIO && !reuse && pending && part.Created && request.Close &&
						files is FileStorageVirtual ? WindowsRename.TryOpenWriter(path, resume: true) : null;
					long length;
					if (finalWriter != null)
					{
						if (finalWriter.Length != part.Length) throw new IOException("Unfinished upload changed on disk");
						finalWriter.Position = part.Length;
						opened = true;
						await finalWriter.WriteAsync(bytes, token).ConfigureAwait(false);
						length = finalWriter.Position;
						header = header with { Writer = finalWriter };
					}
					else if (reuse)
					{
						opened = true;
						if (asyncIO) await session._writer.WriteAsync(bytes, token).ConfigureAwait(false);
						else session._writer.Write(bytes.Span);
						length = session._writer.Position;
						if (request.Close)
						{
							if (session._renameWriter && asyncIO) header = header with { Writer = session._writer };
							else session.CloseWriter();
						}
					}
					else if (asyncIO)
					{
						await using var output = await OpenAsync(path, create, token).ConfigureAwait(false);
						original = output.Position;
						opened = true;
						await output.WriteAsync(bytes, token).ConfigureAwait(false);
						length = output.Position;
					}
					else
					{
						using var output = create ? File.Open(path, FileMode.CreateNew, FileAccess.Write) : StreamHelper.OpenAppend(path);
						opened = true;
						output.Write(bytes.Span);
						length = output.Position;
					}
					if (request.Close)
					{
						if (asyncIO) await commitAsync(header).ConfigureAwait(false);
						else commit();
						if (reuse) session.CloseWriter();
						session?.Forget(path);
					}
					else if (session != null)
					{
						session._pending[path] = new Part(length, reuse && OperatingSystem.IsWindows() ? default : File.GetLastWriteTimeUtc(path), Environment.TickCount64, create || part.Created, header);
						Owners[path] = session;
					}
				}
				catch
				{
					if (opened)
					{
						session?.Forget(path);
						if (reuse) session.CloseWriter();
						if (asyncIO && !create && !part.Created)
						{
							// Roll back only the failed append to a pre-existing prefix.
							RestorePrefix(path, original);
						}
						else if (session == null || create || part.Created)
							files.Delete(temporary);
					}
					throw;
				}
			}
			finally { gate.Release(); }
		}

		private static FileStream CreatePart(string path, FileShare share, bool asyncIO)
		{
			FileStream Create() => new(path, FileMode.CreateNew, FileAccess.Write, share, 1, asyncIO);
			try { return Create(); }
			catch (DirectoryNotFoundException)
			{
				// Параллельное удаление последнего файла освободило каталог.
				Directory.CreateDirectory(Path.GetDirectoryName(path));
				return Create();
			}
		}

		private static async ValueTask<FileStream> OpenAsync(string path, bool create, CancellationToken token)
		{
			for (int attempt = 0; ; attempt++)
			{
				token.ThrowIfCancellationRequested();
				try
				{
					if (create) return CreatePart(path, FileShare.None, true);
					return new FileStream(path, FileMode.Append, FileAccess.Write,
						FileShare.None, 1, FileOptions.Asynchronous);
				}
				catch (IOException ex) when (!create && ex.HResult == unchecked((int)0x80070020) && attempt < 4)
				{
					await Task.Delay(2 << attempt, token).ConfigureAwait(false);
				}
			}
		}

		private void Forget(string path)
		{
			if (_pending.Remove(path))
				Owners.TryRemove(path, out _);
		}

		internal async ValueTask AbortAsync(ILocalLogger logger)
		{
			foreach (var pair in _pending)
			{
				var gate = Sync(pair.Key);
				await gate.WaitAsync().ConfigureAwait(false);
				try
				{
					try
					{
						bool held = Paths.Equals(_writerPath, pair.Key);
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
				finally { gate.Release(); }
			}
			_pending.Clear();
			CloseWriter();
		}

		internal static void DeleteTemp(string temporary, IFileStorageVirtual files)
		{
			var path = Path.GetFullPath(temporary);
			var gate = Sync(path);
			gate.Wait();
			try
			{
				// Сохраняем запись о части до следующего блока, чтобы он
				// не мог завершить отменённую загрузку без её начала.
				if (Owners.TryGetValue(path, out var owner) && Paths.Equals(owner._writerPath, path))
					owner.CloseWriter();
				files.Delete(temporary);
			}
			finally { gate.Release(); }
		}

		internal static void DeleteExpired(string temporary, DateTime cutoff, IFileStorageVirtual files)
		{
			var path = Path.GetFullPath(temporary);
			var gate = Sync(path);
			gate.Wait();
			try
			{
				if (Owners.ContainsKey(path))
					return;
				var info = new FileInfo(path);
				if (info.Exists && info.LastWriteTimeUtc < cutoff && info.CreationTimeUtc < cutoff)
					files.Delete(temporary);
			}
			finally { gate.Release(); }
		}
	}
}
