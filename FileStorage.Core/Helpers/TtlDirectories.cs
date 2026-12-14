using System;
using System.Collections.Generic;

namespace FileStorage.Core.Helpers
{
	// Несколько удалений в одной папке требуют только одной проверки на пустоту.
	internal sealed class TtlDirectories : IDisposable
	{
		private readonly HashSet<string> _pending = new(StringComparer.Ordinal);

		internal void Add(string directory)
		{
			lock (_pending)
			{
				_pending.Add(directory);
				if (_pending.Count >= 512) Flush();
			}
		}

		private void Flush()
		{
			foreach (var directory in _pending)
				FileStorageVirtual.TryRemoveEmptyDirectory(directory);
			_pending.Clear();
		}

		// К этому моменту Parallel.ForEach завершён.
		public void Dispose() => Flush();
	}
}
