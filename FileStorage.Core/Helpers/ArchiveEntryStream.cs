using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Helpers
{
	// Чтение без временной копии. При перемотке назад повторно открываем запись ZIP.
	internal sealed class ArchiveEntryStream : Stream
	{
		private readonly ZipArchive _zip;
		private Stream _input;
		private long _decoded;
		private long _position;

		internal static ArchiveEntryStream Open(string path)
		{
			var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
				65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
			try
			{
				var zip = new ZipArchive(file, ZipArchiveMode.Read);
				if (zip.Entries.Count == 1) return new ArchiveEntryStream(zip);
				zip.Dispose();
				return null;
			}
			catch { file.Dispose(); throw; }
		}

		internal ArchiveEntryStream(ZipArchive zip)
		{
			_zip = zip;
			Length = zip.Entries[0].Length;
			_input = zip.Entries[0].Open();
		}

		public override bool CanRead => _input != null;
		public override bool CanSeek => CanRead;
		public override bool CanWrite => false;
		public override long Length { get; }
		public override long Position
		{
			get => _position;
			set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
		}

		public override long Seek(long offset, SeekOrigin origin) => Position = checked(offset + (origin switch
		{
			SeekOrigin.Begin => 0L,
			SeekOrigin.Current => Position,
			SeekOrigin.End => Length,
			_ => throw new ArgumentOutOfRangeException(nameof(origin))
		}));

		private void Rewind()
		{
			if (_input == null) throw new ObjectDisposedException(nameof(ArchiveEntryStream));
			if (_decoded <= Position) return;
			_input.Dispose();
			_input = _zip.Entries[0].Open();
			_decoded = 0;
		}

		public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

		public override int Read(Span<byte> buffer)
		{
			Rewind();
			if (Position >= Length || buffer.IsEmpty) return 0;
			Span<byte> scratch = stackalloc byte[4096];
			while (_decoded < Position)
				Advance(_input.Read(scratch[..(int)Math.Min(Position - _decoded, scratch.Length)]));
			int n = _input.Read(buffer[..(int)Math.Min(Length - Position, buffer.Length)]);
			Advance(n);
			_position = _decoded;
			return n;
		}

		public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
			ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			Rewind();
			if (Position >= Length || buffer.IsEmpty) return 0;
			if (_decoded < Position)
			{
				var scratch = ArrayPool<byte>.Shared.Rent(65536);
				try
				{
					while (_decoded < Position)
						Advance(await _input.ReadAsync(scratch.AsMemory(0, (int)Math.Min(Position - _decoded, scratch.Length)), cancellationToken).ConfigureAwait(false));
				}
				finally { ArrayPool<byte>.Shared.Return(scratch); }
			}
			int n = await _input.ReadAsync(buffer[..(int)Math.Min(Length - Position, buffer.Length)], cancellationToken).ConfigureAwait(false);
			Advance(n);
			_position = _decoded;
			return n;
		}

		private void Advance(int n)
		{
			if (n == 0) throw new EndOfStreamException();
			_decoded += n;
		}

		public override void Flush() { }
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		protected override void Dispose(bool disposing)
		{
			if (disposing && _input != null)
			{
				try { _input.Dispose(); }
				finally { _input = null; _zip.Dispose(); }
			}
			base.Dispose(disposing);
		}
	}
}
