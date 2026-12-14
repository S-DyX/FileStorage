using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;

namespace FileStorage.Core.Helpers
{
	/// <summary>
	/// A stored file may be kept as a zip archive "&lt;file&gt;.zip" with a single entry. The storages check the
	/// plain file first and then its archive, so no database or extra fields are needed.
	/// </summary>
	internal static class FileArchive
	{
		/// <summary>
		/// Extension of an archived file.
		/// </summary>
		public const string Extension = ".zip";

		/// <summary>
		/// Archives with smaller content are unpacked into memory, larger ones — into a cached temporary file.
		/// </summary>
		private const long MemoryThreshold = 1024 * 1024;

		/// <summary>
		/// Name of the archive of the file.
		/// </summary>
		public static string GetArchiveName(string fileName)
		{
			return fileName + Extension;
		}

		/// <summary>
		/// Name of the stored file: the archive extension is removed.
		/// </summary>
		public static string GetStoredName(string fileName)
		{
			return fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
				? fileName.Substring(0, fileName.Length - Extension.Length)
				: fileName;
		}

		/// <summary>
		/// Compresses <paramref name="source"/> into <paramref name="archive"/> when the type of the file is
		/// compressible and the archive is small enough. Returns false (and leaves no archive) otherwise.
		/// </summary>
		/// <param name="source">File to compress.</param>
		/// <param name="archive">Archive to create.</param>
		/// <param name="entryName">Name of the entry in the archive (the file id).</param>
		/// <param name="settings">Compression settings; null — do not compress.</param>
		/// <param name="logger">Logger of compression errors.</param>
		/// <param name="writer">Optional completed writer for the same temporary file.</param>
		public static bool TryCompress(string source, string archive, string entryName, FileCompressionSettings settings, ILocalLogger logger, FileStream writer = null)
		{
			if (settings == null || !settings.Enabled)
				return false;

			try
			{
				var length = writer?.Length ?? new FileInfo(source).Length;
				if (length < settings.MinSize || length > settings.MaxSize || !IsCompressible(source, settings))
					return false;

				using (var output = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
				using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
				{
					var entry = zip.CreateEntry(entryName, settings.Level);
					using (var entryStream = entry.Open())
					using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, writer == null ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete, 81920))
					{
						input.CopyTo(entryStream);
					}
				}

				if (new FileInfo(archive).Length <= length * settings.MaxRatio)
					return true;
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
			{
				// the file is saved as is if it can not be compressed
				logger?.Error($"Can not compress {source}", e);
			}

			TryDelete(archive);
			return false;
		}

		/// <summary>
		/// Size of the archived file (the size of its content, not of the archive); -1 if the archive is not valid.
		/// </summary>
		public static long GetLength(string archive)
		{
			try
			{
				// Only the central directory of a single-entry archive is needed here.
				using var file = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 512);
				using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
				{
					return zip.Entries.Count == 1 ? zip.Entries[0].Length : -1;
				}
			}
			catch (InvalidDataException)
			{
				return -1;
			}
		}

		/// <summary>
		/// Seekable read only stream with the content of the archive; null if the archive is not valid.
		/// </summary>
		public static Stream OpenRead(string archive)
		{
			var info = new FileInfo(archive);
			using (var zip = ZipFile.OpenRead(archive))
			{
				if (zip.Entries.Count != 1)
					return null;

				var entry = zip.Entries[0];
				if (entry.Length > MemoryThreshold)
					return DecompressedFileCache.Open(info, entry) ?? ArchiveEntryStream.Open(archive);

				// Stream.ReadExactly is not available in .NET 6
				var result = new MemoryStream((int)entry.Length);
				using (var input = entry.Open())
				{
					input.CopyTo(result);
				}
				result.Position = 0;
				return result;
			}
		}

		internal static async ValueTask<Stream> OpenTcpReadAsync(string path, CancellationToken token)
		{
			var info = new FileInfo(path);
			info.Refresh();
			var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
				65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
			ZipArchive zip = null;
			bool transferred = false;
			try
			{
				zip = new ZipArchive(file, ZipArchiveMode.Read);
				if (zip.Entries.Count != 1) return null;
				var entry = zip.Entries[0];
				if (entry.Length > MemoryThreshold)
				{
					var cached = await DecompressedFileCache.OpenAsync(info, entry, token).ConfigureAwait(false);
					if (cached != null) return cached;
				}
				var stream = new ArchiveEntryStream(zip);
				transferred = true;
				return stream;
			}
			finally
			{
				if (!transferred)
				{
					if (zip == null) await file.DisposeAsync().ConfigureAwait(false);
					else zip.Dispose();
				}
			}
		}

		/// <summary>
		/// Unpacks the archive into <paramref name="target"/> (overwrites it).
		/// </summary>
		public static void Extract(string archive, string target)
		{
			using (var zip = ZipFile.OpenRead(archive))
			{
				if (zip.Entries.Count != 1)
					throw new InvalidDataException($"{archive} is not an archive of a stored file");

				using (var input = zip.Entries[0].Open())
				using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
				{
					input.CopyTo(output);
				}
			}
		}

		/// <summary>
		/// Is the type of the file (by its signature) in the list of compressible types.
		/// </summary>
		internal static bool IsCompressible(string fileName, FileCompressionSettings settings)
		{
			var signature = FileSignatureDetector.Detect(fileName);
			return signature == null
				? settings.CompressUnknown
				: settings.Extensions?.Contains(signature.Extension) == true;
		}

		internal static void TryDelete(string fileName)
		{
			try
			{
				if (!string.IsNullOrEmpty(fileName) && File.Exists(fileName))
					File.Delete(fileName);
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
			{
				// the file is in use: it is removed by the next cleanup
			}
		}
	}

	/// <summary>
	/// Unpacked copies of large archives in the temporary folder. Partial reads (getbytes, Range requests)
	/// open the file many times: without the cache every read would unpack the archive from the start.
	/// A copy is removed after <see cref="IdleTime"/> without reads or when the archive changes.
	/// </summary>
	internal static class DecompressedFileCache
	{
		private static long _reserved;
		private static readonly long Limit = long.TryParse(Environment.GetEnvironmentVariable("FILESTORAGE_ArchiveCacheBytes"), out var configured)
			&& configured >= 0 ? configured : 1L << 30;

		private static bool Reserve(long size)
		{
			while (true)
			{
				long used = Interlocked.Read(ref _reserved);
				if (size > Limit - used) return false;
				if (Interlocked.CompareExchange(ref _reserved, used + size, used) == used) return true;
			}
		}

		private static void Release(CacheItem item)
		{
			if (item.FileName == null) return;
			FileArchive.TryDelete(item.FileName);
			if (!File.Exists(item.FileName)) Interlocked.Add(ref _reserved, -item.Size);
			item.FileName = null;
		}

		private static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(5);
		private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
		private static readonly ConcurrentDictionary<string, CacheItem> Items = new ConcurrentDictionary<string, CacheItem>(StringComparer.Ordinal);
		private static readonly string CacheDirectory = CreateCacheDirectory();
		private static readonly Timer CleanupTimer = CreateTimer();

		private static Timer CreateTimer()
		{
			if (ExecutionContext.IsFlowSuppressed())
				return new Timer(_ => Cleanup(), null, CleanupInterval, CleanupInterval);
			using (ExecutionContext.SuppressFlow())
				return new Timer(_ => Cleanup(), null, CleanupInterval, CleanupInterval);
		}

		/// <summary>
		/// Read only stream over the unpacked copy of the archive entry.
		/// </summary>
		public static Stream Open(FileInfo archive, ZipArchiveEntry entry) =>
			OpenCore(archive, entry, false, default).GetAwaiter().GetResult();

		internal static ValueTask<Stream> OpenAsync(FileInfo archive, ZipArchiveEntry entry, CancellationToken token) =>
			OpenCore(archive, entry, true, token);

		private static async ValueTask<Stream> OpenCore(FileInfo archive, ZipArchiveEntry entry, bool asyncIO, CancellationToken token)
		{
			while (true)
			{
				var item = Items.GetOrAdd(archive.FullName, _ => new CacheItem());
				if (asyncIO) await item.Gate.WaitAsync(token).ConfigureAwait(false);
				else item.Gate.Wait();
				try
				{
					// the item was removed by the cleanup while we were waiting for the lock
					if (item.IsRemoved)
						continue;

					if (item.FileName == null || item.ArchiveWriteTime != archive.LastWriteTimeUtc
						|| item.ArchiveLength != archive.Length || !File.Exists(item.FileName))
					{
						Release(item);
						var fileName = Path.Combine(CacheDirectory, Guid.NewGuid().ToString("N"));
						if (!Reserve(entry.Length))
						{
							item.IsRemoved = true;
							Items.TryRemove(archive.FullName, out _);
							return null;
						}
						item.Size = entry.Length;
						item.FileName = fileName;
						try
						{
							using (var input = entry.Open())
							using (var output = new FileStream(fileName, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, asyncIO))
							{
								var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
								try
								{
									long left = entry.Length;
									while (left > 0)
									{
										int take = (int)Math.Min(buffer.Length, left);
										int n = asyncIO ? await input.ReadAsync(buffer.AsMemory(0, take), token).ConfigureAwait(false)
											: input.Read(buffer, 0, take);
										if (n == 0) throw new EndOfStreamException();
										if (asyncIO) await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
										else output.Write(buffer, 0, n);
										left -= n;
									}
									if (asyncIO ? await input.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0 : input.ReadByte() != -1)
										throw new InvalidDataException();
								}
								finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
							}
						}
						catch
						{
							Release(item);
							throw;
						}

						item.ArchiveWriteTime = archive.LastWriteTimeUtc;
						item.ArchiveLength = archive.Length;
					}

					item.LastAccess = DateTime.UtcNow;
					// FileShare.Delete: the copy may be removed while it is read
					return new FileStream(item.FileName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, asyncIO ? 1 : 81920, asyncIO);
				}
				finally { item.Gate.Release(); }
			}
		}

		private static void Cleanup()
		{
			var expired = DateTime.UtcNow - IdleTime;
			foreach (var pair in Items)
			{
				var item = pair.Value;
				if (!item.Gate.Wait(0)) continue;
				try
				{
					if (item.LastAccess > expired)
						continue;
					item.IsRemoved = true;
					Release(item);
					Items.TryRemove(pair.Key, out _);
				}
				finally { item.Gate.Release(); }
			}
		}

		private static string CreateCacheDirectory()
		{
			// a folder per process: several FileStorage servers on one host do not delete each other's files
			var directory = Path.Combine(Path.GetTempPath(), "filestorage-archives", Environment.ProcessId.ToString());
			if (Directory.Exists(directory))
				Directory.Delete(directory, true);
			Directory.CreateDirectory(directory);
			AppDomain.CurrentDomain.ProcessExit += (_, _) =>
			{
				try
				{
					Directory.Delete(directory, true);
				}
				catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
				{
				}
			};
			return directory;
		}

		private sealed class CacheItem
		{
			internal readonly SemaphoreSlim Gate = new(1, 1);
			public long Size { get; set; }
			public string FileName { get; set; }

			public DateTime ArchiveWriteTime { get; set; }

			public long ArchiveLength { get; set; }

			public DateTime LastAccess { get; set; }

			public bool IsRemoved { get; set; }
		}
	}
}
