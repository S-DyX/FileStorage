using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using System;
using System.Buffers;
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

		private static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
			FileShare.None, 4096, Options);

		private static Stream OpenStored(string path, IFileStorageVirtual files)
		{
			if (files.Exists(path)) return Open(path);
			var archive = FileArchive.GetArchiveName(path);
			if (!files.Exists(archive)) throw new FileNotFoundException("Stored file not found", path);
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

		private static async ValueTask<int> FillAsync(Stream input, Memory<byte> buffer, CancellationToken token)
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

		private static async Task<bool> EqualAsync(string path, string temp, CancellationToken token)
		{
			await using var first = Open(path);
			await using var second = Open(temp);
			var buffer = ArrayPool<byte>.Shared.Rent(Block * 2);
			try
			{
				while (true)
				{
					int n = await FillAsync(first, buffer.AsMemory(0, Block), token).ConfigureAwait(false);
					if (n != await FillAsync(second, buffer.AsMemory(Block, Block), token).ConfigureAwait(false) ||
						!buffer.AsSpan(0, n).SequenceEqual(buffer.AsSpan(Block, n))) return false;
					if (n == 0) return true;
				}
			}
			finally { ArrayPool<byte>.Shared.Return(buffer); }
		}

		internal static async Task<(bool Same, bool Compressed)> PrepareAsync(string path, string temp,
			FileCompressionSettings settings, ILocalLogger logger, CancellationToken token, bool contentAddressed = false)
		{
			var length = new FileInfo(temp).Length;
			var target = new FileInfo(path);
			if (target.Exists && target.Length == length && (contentAddressed || await EqualAsync(path, temp, token).ConfigureAwait(false)))
				return (true, false);
			if (settings == null || !settings.Enabled || length < settings.MinSize || length > settings.MaxSize)
				return (false, false);
			try
			{
				if (!FileArchive.IsCompressible(temp, settings)) return (false, false);
				var archive = temp + FileArchive.Extension + ".tmp";
				await using (var output = Create(archive))
				using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
				{
					await using var entry = zip.CreateEntry(target.Name, settings.Level).Open();
					await using var source = Open(temp);
					await source.CopyToAsync(entry, Block, token).ConfigureAwait(false);
				}
				return (false, new FileInfo(archive).Length <= length * settings.MaxRatio);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
			{
				logger?.Error($"Can not compress {temp}", ex);
				return (false, false);
			}
		}

		internal static async Task<string> StageAsync(Stream input, string temp, bool hash, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			await using var output = Create(temp);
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
