using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using System;
using System.Buffers;
using Microsoft.Win32.SafeHandles;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Helpers
{
	internal static class AsyncDisk
	{
		private const int Block = 64 * 1024;
		private const FileOptions Options = FileOptions.Asynchronous | FileOptions.SequentialScan;

		private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete, 1, Options);

		private static async ValueTask<FileStream> OpenComparisonAsync(string path, CancellationToken token)
		{
			for (int attempt = 0; ; attempt++)
			{
				token.ThrowIfCancellationRequested();
				try { return Open(path); }
				catch (Exception ex) when (WindowsRename.Retry(ex, attempt))
				{
					PublicationMetrics.Count(PublicationMetrics.CompareRetries);
					await Task.Delay(2 << attempt, token).ConfigureAwait(false);
				}
			}
		}

		private static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
			FileShare.None, 4096, Options);

		internal static ValueTask<Stream> OpenTcpReadAsync(string path, IFileStorageVirtual files, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			if (files.Exists(path)) return new ValueTask<Stream>(Open(path));
			var archive = FileArchive.GetArchiveName(path);
			return files.Exists(archive) ? FileArchive.OpenTcpReadAsync(archive, token) : default;
		}

		private static Stream OpenStored(string path, IFileStorageVirtual files)
		{
			if (files.Exists(path)) return Open(path);
			var archive = FileArchive.GetArchiveName(path);
			if (!files.Exists(archive))
				throw new FileNotFoundException("Stored file not found", path);
			return ArchiveEntryStream.Open(archive) ?? throw new InvalidDataException(archive);
		}

		internal static async Task CopyToAsync(string path, IFileStorageVirtual files, Stream output, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			await using var input = OpenStored(path, files);
			await input.CopyToAsync(output, Block, token).ConfigureAwait(false);
		}

		internal static async Task<int> ReadAsync(string path, IFileStorageVirtual files, Memory<byte> buffer,
			long offset, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			await using var input = OpenStored(path, files);
			input.Position = offset;
			return await FillAsync(input, buffer, token).ConfigureAwait(false);
		}

		internal static async ValueTask<int> FillAsync(Stream input, Memory<byte> buffer, CancellationToken token)
		{
			int total = 0;
			while (total < buffer.Length)
			{
				int n = await input.ReadAsync(buffer[total..], token).ConfigureAwait(false);
				if (n == 0) break;
				total += n;
			}
			return total;
		}

		// Только для нового одноблочного сеанса. Старые .tmp всегда дописываются.
		internal static async ValueTask<bool> SameBytesAsync(FileInfo target, ReadOnlyMemory<byte> bytes, CancellationToken token)
		{
			if (!target.Exists || target.Length != bytes.Length) return false;
			await using var input = await OpenComparisonAsync(target.FullName, token).ConfigureAwait(false);
			var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(bytes.Length, 256 * 1024));
			try
			{
				int position = 0;
				while (position < bytes.Length)
				{
					int n = await input.ReadAsync(buffer.AsMemory(0, Math.Min(bytes.Length - position, buffer.Length)), token).ConfigureAwait(false);
					if (n == 0 || !bytes.Span.Slice(position, n).SequenceEqual(buffer.AsSpan(0, n))) return false;
					position += n;
				}
				return input.Length == bytes.Length;
			}
			finally { ArrayPool<byte>.Shared.Return(buffer); }
		}

		// Пробы дают только ранний отказ. Даже при совпадении всех проб
		// равенство подтверждаем полным побайтовым сравнением.
		private static async ValueTask<bool> MatchesAtAsync(FileStream first, FileStream second,
			long offset, byte[] buffer, CancellationToken token)
		{
			first.Position = second.Position = offset;
			return await MatchBlockAsync(first, second, buffer, 4096, token).ConfigureAwait(false);
		}

		private static async ValueTask<bool> MatchBlockAsync(FileStream first, FileStream second,
			byte[] buffer, int size, CancellationToken token)
		{
			// Области не пересекаются. Даже при отмене дожидаемся обоих чтений,
			// прежде чем вернуть массив в пул и закрыть потоки.
			var left = FillAsync(first, buffer.AsMemory(0, size), token);
			int a, b;
			try { b = await FillAsync(second, buffer.AsMemory(size, size), token).ConfigureAwait(false); }
			finally { a = await left.ConfigureAwait(false); }
			return a == size && b == size && buffer.AsSpan(0, size).SequenceEqual(buffer.AsSpan(size, size));
		}

		private static async ValueTask<bool> EqualAsync(string path, string temp, UploadHeader header, CancellationToken token)
		{
			await using var first = await OpenComparisonAsync(path, token).ConfigureAwait(false);
			long length = first.Length;
			bool probe = length >= 1024 * 1024;
			int chunk = (int)Math.Clamp(length, 4096, probe ? 512 * 1024 : 256 * 1024);
			var buffer = ArrayPool<byte>.Shared.Rent(probe ? 8192 : chunk * 2);
			try
			{
				if (header.Prefix is ulong prefix)
				{
					int n = await FillAsync(first, buffer.AsMemory(0, 4096), token).ConfigureAwait(false);
					if (n < 8 || BitConverter.ToUInt64(buffer, 0) != prefix) return false;
				}
				await using var second = Open(temp);
				if (second.Length != length) return false;
				if (probe)
				{
					if (!await MatchesAtAsync(first, second, length - 4096, buffer, token).ConfigureAwait(false) ||
						!await MatchesAtAsync(first, second, length / 2, buffer, token).ConfigureAwait(false))
						return false;
					var large = ArrayPool<byte>.Shared.Rent(chunk * 2);
					ArrayPool<byte>.Shared.Return(buffer);
					buffer = large;
				}
				first.Position = second.Position = 0;
				for (long remaining = length; remaining > 0; remaining -= chunk)
				{
					int size = (int)Math.Min(remaining, chunk);
					if (!await MatchBlockAsync(first, second, buffer, size, token).ConfigureAwait(false))
						return false;
				}
				return first.Length == length && second.Length == length;
			}
			finally { ArrayPool<byte>.Shared.Return(buffer); }
		}

		internal readonly record struct PreparedFile(long Length, bool Same, bool Compressed, SafeFileHandle Handle = null);

		internal static bool MayCompress(FileCompressionSettings settings, long length, string extension) =>
			settings != null && settings.Enabled && length >= settings.MinSize && length <= settings.MaxSize &&
			(extension == null || (extension.Length == 0 ? settings.CompressUnknown : settings.Extensions?.Contains(extension) == true));

		internal static async Task<PreparedFile> PrepareAsync(string path, string temp,
			FileCompressionSettings settings, ILocalLogger logger, CancellationToken token, bool contentAddressed = false, UploadHeader header = default,
			Action<long> reserveArchive = null)
		{
			if (header.Handle != null)
				return new PreparedFile(header.StagedBytes.Length, false, false, header.Handle);
			var length = header.Writer?.Length ?? new FileInfo(temp).Length;
			FileInfo target = header.Compared ? null : new FileInfo(path);
			var staged = header.StagedBytes;
			bool buffered = !staged.IsEmpty && staged.Length == length;
			if (target?.Exists == true && target.Length == length)
			{
				if (contentAddressed || (buffered
					? await SameBytesAsync(target, staged, token).ConfigureAwait(false)
					: await EqualAsync(path, temp, header, token).ConfigureAwait(false)))
					return new PreparedFile(length, true, false);
			}
			if (!MayCompress(settings, length, header.Extension))
				return new PreparedFile(length, false, false);
			try
			{
				var extension = header.Extension;
				if (extension == null)
				{
					await using var probe = Open(temp);
					extension = await FileSignatureDetector.ReadExtensionAsync(probe, token).ConfigureAwait(false);
				}
				if (header.Extension == null && !MayCompress(settings, length, extension))
					return new PreparedFile(length, false, false);
				// Allow for deflate expansion, ZIP headers and the entry name.
				reserveArchive?.Invoke(checked(length + length / 16 + 65536));
				var archive = temp + FileArchive.Extension + ".tmp";
				await using (var output = Create(archive))
				using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
				{
					await using var entry = zip.CreateEntry(Path.GetFileName(path), settings.Level).Open();
					if (buffered) await entry.WriteAsync(staged, token).ConfigureAwait(false);
					else
					{
						await using var source = Open(temp);
						await source.CopyToAsync(entry, Block, token).ConfigureAwait(false);
					}
				}
				return new PreparedFile(length, false, new FileInfo(archive).Length <= length * settings.MaxRatio);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
			{
				logger?.Error($"Can not compress {temp}", ex);
				return new PreparedFile(length, false, false);
			}
		}

		internal static async Task<string> StageAsync(Stream input, string temp, bool hash, CancellationToken token, FileStream writer)
		{
			token.ThrowIfCancellationRequested();
			await using var owned = writer == null ? Create(temp) : null;
			var output = writer ?? owned;
			if (!hash)
			{
				await input.CopyToAsync(output, Block, token).ConfigureAwait(false);
				return null;
			}
			using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
			var buffer = ArrayPool<byte>.Shared.Rent(Block);
			try
			{
				int n;
				while ((n = await input.ReadAsync(buffer.AsMemory(0, Block), token).ConfigureAwait(false)) != 0)
				{
					sha.AppendData(buffer, 0, n);
					await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
				}
				return sha.GetHashAndReset().GetHashString();
			}
			finally { ArrayPool<byte>.Shared.Return(buffer); }
		}

		internal static async Task<long> AppendAsync(string path, IFileStorageVirtual files, ReadOnlyMemory<byte> data, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			string archive = FileArchive.GetArchiveName(path);
			if (!files.Exists(path) && files.Exists(archive))
			{
				string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
				try
				{
					await using (var output = Create(temp))
					{
						await CopyToAsync(path, files, output, token).ConfigureAwait(false);
						await output.WriteAsync(data, token).ConfigureAwait(false);
					}
					token.ThrowIfCancellationRequested();
					files.Move(temp, path);
					files.Delete(archive);
					return new FileInfo(path).Length;
				}
				finally { FileArchive.TryDelete(temp); }
			}

			await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
				FileShare.ReadWrite | FileShare.Delete, 1, Options);
			await stream.WriteAsync(data, token).ConfigureAwait(false);
			if (!files.Exists(path)) files.Add(path);
			return stream.Length;
		}
	}
}
