using FileStorage.Core.Entities;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Interfaces
{
	public partial class FileStorageLog
	{
		internal const string SnapshotName = "index.snapshot";
		private const int SnapshotVersion = 1;
		private const int DigestBytes = 32;
		private const long RefreshBytes = 4 * 1024 * 1024;
		private bool _snapshotNeeded;
		private long _tailBytes;
		private string SnapshotPath => Path.Join(GetRootLogDir(), SnapshotName);

		private static byte[] HashPrefix(Stream input, long length)
		{
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
			try
			{
				while (length > 0)
				{
					int read = input.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
					if (read == 0) throw new EndOfStreamException();
					hash.AppendData(buffer, 0, read);
					length -= read;
				}
				return hash.GetHashAndReset();
			}
			finally { ArrayPool<byte>.Shared.Return(buffer); }
		}

		private static bool CacheError(Exception ex) => ex is IOException or UnauthorizedAccessException
			or InvalidDataException or ArgumentException or FormatException or OverflowException or CryptographicException;

		private static readonly SemaphoreSlim SnapshotSlots = new(2);
		// Вытеснение множества журналов не должно удерживать все их индексы в очереди.
		private static readonly SemaphoreSlim BackgroundCapacity = new(4);
		private Task _snapshotTask = Task.CompletedTask;
		private long _generation;

		// Под _syncSave фиксируем только метаданные и границы групп. Один писатель
		// на журнал, не более двух одновременных сохранений на процесс.
		private void SaveSnapshot(bool closing = false)
		{
			SaveRange();
			if (!_snapshotTask.IsCompleted || _scope == null || _files.Count == 0 || _newEvents.Count != 0 ||
				(!_snapshotNeeded && _tailBytes < RefreshBytes)) return;
			var files = _files.Select(file => new FileInfoLocal
			{
				FileName = file.FileName, Position = file.Position, LastWriteTimeUtc = file.LastWriteTimeUtc
			}).ToArray();
			if (!closing && !BackgroundCapacity.Wait(0)) return;
			var generation = _generation;
			var tail = _tailBytes;
			_trackRange = true;
			EventMessageScope.Snapshot snapshot = null;
			try
			{
				snapshot = new EventMessageScope.Snapshot(_scope);
				_snapshotTask = Task.Run(async () =>
				{
					try
					{
						await SnapshotSlots.WaitAsync().ConfigureAwait(false);
						try
						{
							lock (_syncSave)
								if (_generation != generation) return;
							WriteSnapshot(snapshot, files, generation, tail);
						}
						finally { SnapshotSlots.Release(); }
					}
					finally
					{
						snapshot.Dispose();
						if (!closing) BackgroundCapacity.Release();
					}
				});
			}
			catch
			{
				snapshot?.Dispose();
				if (!closing) BackgroundCapacity.Release();
				throw;
			}
		}

		private bool MatchesBoundary(FileInfoLocal file, FileStream source)
		{
			var stamp = File.GetLastWriteTimeUtc(file.FileName);
			long length = source.Length;
			if (length == file.Position && stamp == file.LastWriteTimeUtc) return true;
			// Не связываем старый индекс с префиксом подменённого файла.
			// Рост до открытия дескриптора допустим только при собственном дописывании.
			AppendRange range;
			lock (_syncSave) range = _append;
			if (range == null || range.Path != file.FileName || range.Start > file.Position ||
				range.End <= file.Position || (range.Start == file.Position && range.Before != file.LastWriteTimeUtc.Ticks))
				return false;
			return source.Length == range.End && File.GetLastWriteTimeUtc(file.FileName).Ticks == range.After;
		}

		private void WriteSnapshot(EventMessageScope.Snapshot snapshot, FileInfoLocal[] files, long generation, long tail)
		{
			var path = SnapshotPath;
			var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
					FileShare.None, ReadBufferSize, FileOptions.SequentialScan))
				{
					stream.Position = DigestBytes;
					using var hash = SHA256.Create();
					using (var crypto = new CryptoStream(stream, hash, CryptoStreamMode.Write, leaveOpen: true))
					using (var buffer = new BufferedStream(crypto, ReadBufferSize))
					using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
					{
						writer.Write(SnapshotVersion);
						writer.Write(files.Length);
						foreach (var file in files)
						{
							using var source = new FileStream(file.FileName, FileMode.Open, FileAccess.Read,
								FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
							if (!MatchesBoundary(file, source)) return;
							writer.Write(Path.GetRelativePath(GetRootLogDir(), file.FileName));
							writer.Write(file.Position);
							writer.Write(file.LastWriteTimeUtc.Ticks);
							writer.Write(HashPrefix(source, file.Position));
						}
						snapshot.Write(writer);
					}
					stream.Position = 0;
					stream.Write(hash.Hash);
					stream.Flush(true);
				}
				lock (_syncSave)
				{
					if (_generation != generation) return;
					File.Move(temporary, path, overwrite: true);
					_snapshotNeeded = false;
					_tailBytes -= tail;
					if (_tailBytes == 0 && _scope != null)
					{
						_append = null;
						_appendDirty = false;
						File.Delete(files[^1].FileName + ".append");
					}
				}
			}
			catch (Exception ex) when (CacheError(ex)) { /* Кеш необязателен. */ }
			finally
			{
				try { File.Delete(temporary); }
				catch (Exception ex) when (CacheError(ex)) { }
			}
		}

		private bool ReadSnapshot(EventMessageScope scope, List<KeyValuePair<DateTime, string>> logs,
			List<FileInfoLocal> files)
		{
			if (logs.Count == 0 || !File.Exists(SnapshotPath)) return false;
			try
			{
				using var stream = new FileStream(SnapshotPath, FileMode.Open, FileAccess.Read,
					FileShare.Read | FileShare.Delete, ReadBufferSize, FileOptions.SequentialScan);
				if (stream.Length < DigestBytes + 8) return false;
				var checksum = new byte[DigestBytes];
				if (stream.Read(checksum) != DigestBytes) return false;
				using var hash = SHA256.Create();
				using var crypto = new CryptoStream(stream, hash, CryptoStreamMode.Read, leaveOpen: true);
				using var buffer = new BufferedStream(crypto, ReadBufferSize);
				using var reader = new BinaryReader(buffer, Encoding.UTF8, leaveOpen: true);
				if (reader.ReadInt32() != SnapshotVersion) return false;
				int count = reader.ReadInt32();
				if (count <= 0 || count > logs.Count) return false;
				for (int i = 0; i < count; i++)
				{
					var path = logs[i].Value;
					if (reader.ReadString() != Path.GetRelativePath(GetRootLogDir(), path)) return false;
					long position = reader.ReadInt64();
					long stamp = reader.ReadInt64();
					var digest = reader.ReadBytes(DigestBytes);
					var info = new FileInfo(path);
					if (position < 0 || info.Length < position) return false;
					if (info.Length == position)
					{
						if (info.LastWriteTimeUtc.Ticks != stamp) return false;
					}
					else
					{
						// Изменение более раннего месяца нарушает порядок воспроизведения.
						if (i != count - 1) return false;
						var range = ReadRange(path);
						if (range == null || range.Start != position || range.Before != stamp ||
							range.End != info.Length || range.After != info.LastWriteTimeUtc.Ticks)
						{
							using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
								FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
							if (!digest.AsSpan().SequenceEqual(HashPrefix(source, position))) return false;
						}
					}
					files.Add(new FileInfoLocal { FileName = path, Position = position, LastWriteTimeUtc = info.LastWriteTimeUtc });
				}
				// До проверки конца потока и SHA-256 индекс остаётся локальным.
				scope.ReadSnapshot(reader, stream.Length);
				return buffer.ReadByte() == -1 && checksum.AsSpan().SequenceEqual(hash.Hash);
			}
			catch (Exception ex) when (CacheError(ex)) { return false; }
		}
	}
}
