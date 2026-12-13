using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;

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
