using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	// Живёт до завершения одного запроса Read. Даже при ошибке пользовательского
	// потока или несовпадении RequestId возвращаем все блоки в пул.
	internal sealed class TcpReadBuffer : IDisposable
	{
		private List<byte[]> _blocks;
		private int _blockSize;
		private int _length;

		internal void Take(List<byte[]> blocks, int blockSize, byte[] tail, int count)
		{
			_blockSize = blockSize;
			_length = blocks.Count * blockSize + count;
			if (count > 0)
			{
				var last = ArrayPool<byte>.Shared.Rent(count);
				blocks.Add(last);
				Buffer.BlockCopy(tail, 0, last, 0, count);
			}
			_blocks = blocks;
		}

		internal int CopyTo(Stream output, byte[] fallback, long skip)
		{
			if (_blocks == null)
			{
				if (skip >= fallback.Length)
					return 0;
				output.Write(fallback, (int)skip, fallback.Length - (int)skip);
				return fallback.Length - (int)skip;
			}

			if (skip >= _length)
				return 0;
			int position = (int)skip;
			while (position < _length)
			{
				int offset = position % _blockSize;
				int size = Math.Min(_blockSize - offset, _length - position);
				output.Write(_blocks[position / _blockSize], offset, size);
				position += size;
			}
			return _length - (int)skip;
		}

		internal async ValueTask<int> CopyToAsync(Stream output, byte[] fallback, long skip, CancellationToken token)
		{
			int length = _blocks == null ? fallback.Length : _length;
			if (skip >= length) return 0;
			int position = (int)skip;
			while (position < length)
			{
				int block = _blocks == null ? length : _blockSize;
				int offset = position % block;
				int size = Math.Min(block - offset, length - position);
				var data = _blocks == null ? fallback : _blocks[position / block];
				await output.WriteAsync(data.AsMemory(offset, size), token).ConfigureAwait(false);
				position += size;
			}
			return length - (int)skip;
		}

		public void Dispose()
		{
			if (_blocks == null)
				return;
			foreach (var block in _blocks)
				ArrayPool<byte>.Shared.Return(block);
			_blocks = null;
		}
	}
}
