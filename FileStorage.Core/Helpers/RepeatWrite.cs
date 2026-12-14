using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Helpers
{
	internal static class RepeatWrite
	{
		internal const int ProbeThreshold = 1024 * 1024;
		internal const int Sample = 4096;
		private const int Block = 256 * 1024;

		internal readonly record struct Comparison(bool Compared, bool Same, long Length);

		// One-shot inputs must reach staging untouched. Hash-addressed writes have no target yet.
		internal static async ValueTask<Comparison> CheckAsync(IFileStorageVirtual files, string path,
			Stream input, bool asyncIO, CancellationToken token)
		{
			if (path == null || !input.CanSeek || !input.CanRead) return default;
			long start, length;
			try
			{
				start = input.Position;
				length = input.Length - start;
			}
			catch (NotSupportedException) { return default; }
			if (length < 0) return default;

			ReadOnlyMemory<byte> bytes = default;
			Stream source = input;
			if (input.GetType() == typeof(MemoryStream) && ((MemoryStream)input).TryGetBuffer(out var segment))
			{
				bytes = segment.AsMemory((int)start);
				source = null;
			}

			bool same = await SameAsync(new FileInfo(path), source, bytes, start, length, asyncIO, token).ConfigureAwait(false);
			token.ThrowIfCancellationRequested();
			if (same)
			{
				if (source == null) input.Position = start + length;
				// A caller stream can overlap a delete. Never restore a stale cache entry.
				if (files is FileStorageVirtual && input.GetType() != typeof(MemoryStream)) files.Exists(path);
				else files.Add(path);
			}
			else if (input.Position != start)
				input.Position = start;
			return new Comparison(true, same, length);
		}

		// A sample can rule out equality, never prove it. Use one open handle throughout,
		// even when a concurrent rename replaces the directory entry.
		internal static async ValueTask<bool> SameAsync(FileInfo target, Stream source,
			ReadOnlyMemory<byte> bytes, long start, long length, bool asyncIO, CancellationToken token)
		{
			if (!target.Exists || target.Length != length) return false;
			FileStream opened;
			try
			{
				opened = asyncIO ? await AsyncDisk.OpenComparisonAsync(target.FullName, token).ConfigureAwait(false)
					: StreamHelper.OpenComparison(target.FullName);
			}
			catch (FileNotFoundException) { return false; }
			catch (DirectoryNotFoundException) { return false; }
			using var file = opened;
			if (file.Length != length) return false;

			int size = (int)Math.Min(Block, length);
			bool probeLarge = length >= ProbeThreshold && (source == null || source.GetType() == typeof(MemoryStream) || source.GetType() == typeof(FileStream));
			int copies = source == null ? 1 : 2;
			var buffer = ArrayPool<byte>.Shared.Rent((probeLarge ? Sample : size) * copies);
			try
			{
				if (probeLarge)
				{
					for (int probe = 0; probe < 2; probe++)
					{
						long offset = probe == 0 ? length - Sample : length / 2;
						file.Position = offset;
						if (source != null) source.Position = start + offset;
						if (!await MatchAsync(file, source, bytes, offset, buffer, Sample, asyncIO, token).ConfigureAwait(false))
							return false;
					}
					var large = ArrayPool<byte>.Shared.Rent(size * copies);
					ArrayPool<byte>.Shared.Return(buffer);
					buffer = large;
					file.Position = 0;
					if (source != null) source.Position = start;
				}

				for (long offset = 0; offset < length; offset += size)
				{
					int count = (int)Math.Min(size, length - offset);
					if (!await MatchAsync(file, source, bytes, offset, buffer, count, asyncIO, token).ConfigureAwait(false))
						return false;
				}
				token.ThrowIfCancellationRequested();
				return file.Length == length && (source == null || source.Length == start + length);
			}
			finally { ArrayPool<byte>.Shared.Return(buffer); }
		}

		private static async ValueTask<bool> MatchAsync(FileStream file, Stream source, ReadOnlyMemory<byte> bytes,
			long offset, byte[] buffer, int count, bool asyncIO, CancellationToken token)
		{
			var left = buffer.AsMemory(0, count);
			if (!await FillAsync(file, left, asyncIO, token).ConfigureAwait(false)) return false;
			if (source == null) return left.Span.SequenceEqual(bytes.Span.Slice((int)offset, count));
			var right = buffer.AsMemory(count, count);
			if (!await FillAsync(source, right, asyncIO, token).ConfigureAwait(false)) return false;
			return left.Span.SequenceEqual(right.Span);
		}

		private static async ValueTask<bool> FillAsync(Stream stream, Memory<byte> block, bool asyncIO, CancellationToken token)
		{
			if (asyncIO) return await AsyncDisk.FillAsync(stream, block, token).ConfigureAwait(false) == block.Length;
			while (!block.IsEmpty)
			{
				int read = stream.Read(block.Span);
				if (read == 0) return false;
				block = block[read..];
			}
			return true;
		}
	}
}
