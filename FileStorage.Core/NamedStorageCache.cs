using System;
using System.Collections.Generic;
using System.Linq;
using FileStorage.Core.Interfaces;

namespace FileStorage.Core
{
	// Каталог имён нужен GetNames даже после вытеснения. Слабая ссылка позволяет
	// вернуть тот же объект, пока вызывающий код ещё держит его у себя.
	internal sealed class NamedStorageCache<T> : IDisposable where T : class, IDisposable
	{
		private readonly Dictionary<string, WeakReference<T>> _known = new(StringComparer.Ordinal);
		private readonly Dictionary<string, LinkedListNode<(string Name, T Storage)>> _active = new(StringComparer.Ordinal);
		private readonly LinkedList<(string Name, T Storage)> _recent = new();
		private readonly Func<string, T> _create;
		private readonly Func<T, FileStorageLog> _log;
		private readonly int _capacity;
		private readonly object _changes = new();
		private bool _disposed;

		internal NamedStorageCache(Func<string, T> create, Func<T, FileStorageLog> log)
		{
			_create = create;
			_log = log;
			_capacity = int.TryParse(Environment.GetEnvironmentVariable("FILESTORAGE_StorageCacheCapacity"), out var size)
				&& size > 0 ? size : 128;
		}

		private T FindActive(string key)
		{
			lock (_active)
			{
				if (_disposed)
					throw new ObjectDisposedException(nameof(NamedStorageCache<T>));
				if (!_active.TryGetValue(key, out var node))
					return null;

				_recent.Remove(node);
				_recent.AddFirst(node);
				return node.Value.Storage;
			}
		}

		internal T Get(string name)
		{
			var key = string.IsNullOrWhiteSpace(name) ? "Default" : name;
			var storage = FindActive(key);
			if (storage != null)
				return storage;

			// Промахи сериализованы. Остальные активные хранилища доступны во время
			// сброса журнала вытесняемого хранилища и открытия нового каталога.
			lock (_changes)
			{
				storage = FindActive(key);
				if (storage != null)
					return storage;

				EvictIfFull();
				if (_known.TryGetValue(key, out var weak) && weak.TryGetTarget(out storage))
					_log(storage).Resume();
				else
				{
					storage = _create(key);
					_known[key] = new WeakReference<T>(storage);
				}
				lock (_active)
					_active.Add(key, _recent.AddFirst((key, storage)));
				return storage;
			}
		}

		private void EvictIfFull()
		{
			LinkedListNode<(string Name, T Storage)> victim;
			lock (_active)
			{
				if (_active.Count < _capacity)
					return;
				victim = _recent.Last;
				_recent.RemoveLast();
				_active.Remove(victim.Value.Name);
			}

			try
			{
				_log(victim.Value.Storage).Suspend();
			}
			catch
			{
				lock (_active)
				{
					_recent.AddLast(victim);
					_active.Add(victim.Value.Name, victim);
				}
				throw;
			}
		}

		internal List<string> Names()
		{
			lock (_changes)
				return _known.Keys.ToList();
		}

		public void Dispose()
		{
			lock (_changes)
			{
				lock (_active)
					_disposed = true;

				List<Exception> errors = null;
				foreach (var weak in _known.Values)
				{
					if (!weak.TryGetTarget(out var storage))
						continue;
					try { storage.Dispose(); }
					catch (Exception ex) { (errors ??= new List<Exception>()).Add(ex); }
				}
				_active.Clear();
				_recent.Clear();
				_known.Clear();
				if (errors != null)
					throw new AggregateException(errors);
			}
		}
	}
}
