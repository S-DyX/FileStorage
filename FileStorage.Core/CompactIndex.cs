using System;
using System.Collections.Generic;

namespace FileStorage.Core
{
	// Плотные позиции нужны для выборки по смещению и сортировки по времени.
	// Синхронизацию обеспечивает владелец. Ссылки на записи не переживают изменение индекса.
	internal sealed class CompactIndex<T> where T : struct
	{
		internal struct Entry
		{
			internal CompactKey Key;
			internal T Value;
			internal int Hash;
			internal int Next;
		}

		private const int PageSize = 1024;
		private readonly bool _paths;
		private readonly List<Entry[]> _pages = new();
		private Stack<Entry[]> _spares;

		// Только для неопубликованного индекса. Повторно используем память,
		// но не ключи, значения, ссылки и цепочки из повреждённого снимка.
		internal void RecycleInto(Stack<Entry[]> pages)
		{
			foreach (var page in _pages)
			{
				if (page.Length != PageSize) continue;
				Array.Clear(page);
				pages.Push(page);
			}
			Clear();
		}

		internal void Reuse(Stack<Entry[]> pages) => _spares = pages;

		// В цепочке 0 означает конец, остальные значения равны позиции + 1.
		private int[] _buckets = Array.Empty<int>();
		// Временная маска старших битов хеша для каждой цепочки. При загрузке
		// новых id позволяет не читать случайную страницу, если совпадение исключено.
		private byte[] _hints;
		internal void StartLoading() => _hints = Array.Empty<byte>();
		internal void ReserveForLoad(int entries)
		{
			if (entries > _buckets.Length) Rebuild(BucketCount(entries));
		}

		internal void FinishLoading()
		{
			_hints = null;
			if (_buckets.Length > PageSize && Count <= _buckets.Length / 2)
				Rebuild(BucketCount(Count));
		}

		private static byte Hint(int hash) => (byte)(1 << ((hash >> 29) & 7));
		private string _lastPrefix;
		internal int Count { get; private set; }

		internal CompactIndex(int capacity, bool paths = false)
		{
			if (capacity < 0)
				throw new ArgumentOutOfRangeException(nameof(capacity));
			_paths = paths;
			if (capacity > 0)
				_buckets = new int[BucketCount(capacity)];
		}

		private static int BucketCount(int count)
		{
			int size = 4;
			while (size < count)
				size = checked(size * 2);
			return size;
		}

		internal ref Entry this[int position] =>
			ref _pages[position / PageSize][position % PageSize];

		private int Find(ReadOnlySpan<char> key, int hash)
		{
			if (Count == 0)
				return -1;
			int link = _buckets[hash & (_buckets.Length - 1)];
			while (link != 0)
			{
				ref var entry = ref this[link - 1];
				if (entry.Hash == hash && entry.Key.Matches(key))
					return link - 1;
				link = entry.Next;
			}
			return -1;
		}

		internal int Find(ReadOnlySpan<char> key) => Find(key, string.GetHashCode(key, StringComparison.Ordinal));

		internal ref Entry GetOrAdd(string key, out bool added)
		{
			int hash = StringComparer.Ordinal.GetHashCode(key);
			int existing = Find(key, hash);
			added = existing < 0;
			if (!added)
				return ref this[existing];

			return ref Insert(CompactKey.Create(key, _paths, ref _lastPrefix), hash);
		}

		internal ref Entry GetOrAddId(ReadOnlySpan<char> id, CompactKey key, out bool added)
		{
			int hash = string.GetHashCode(id, StringComparison.Ordinal);
			int existing = _hints is { Length: > 0 } && (_hints[hash & (_hints.Length - 1)] & Hint(hash)) == 0
				? -1 : Find(id, hash);
			added = existing < 0;
			if (!added)
				return ref this[existing];
			return ref Insert(key, hash);
		}

		internal ref Entry Insert(CompactKey key, int hash)
		{
			if (Count == _buckets.Length)
				Rebuild(BucketCount(Count + 1));
			if (Count % PageSize == 0)
				_pages.Add(_buckets.Length >= PageSize && _spares != null && _spares.TryPop(out var spare)
					? spare : new Entry[Math.Min(_buckets.Length, PageSize)]);
			else if (Count < PageSize && Count == _pages[0].Length)
			{
				var first = _pages[0];
				Array.Resize(ref first, first.Length * 2);
				_pages[0] = first;
			}

			ref var entry = ref this[Count];
			entry.Key = key;
			entry.Hash = hash;
			Link(Count++);
			return ref entry;
		}

		private void Link(int position)
		{
			ref var entry = ref this[position];
			int bucket = entry.Hash & (_buckets.Length - 1);
			if (_hints is { Length: > 0 }) _hints[bucket] |= Hint(entry.Hash);
			ref int head = ref _buckets[bucket];
			entry.Next = head;
			head = position + 1;
		}

		private void Rebuild(int size)
		{
			_buckets = new int[size];
			if (_hints != null && size >= 4096) _hints = new byte[size];
			int position = 0;
			foreach (var page in _pages)
			{
				int length = Math.Min(Count - position, page.Length);
				for (int i = 0; i < length; i++)
				{
					ref var entry = ref page[i];
					int bucket = entry.Hash & (size - 1);
					if (_hints is { Length: > 0 }) _hints[bucket] |= Hint(entry.Hash);
					ref int head = ref _buckets[bucket];
					entry.Next = head;
					head = ++position;
				}
			}
		}

		private void Unlink(int position)
		{
			ref var entry = ref this[position];
			ref int link = ref _buckets[entry.Hash & (_buckets.Length - 1)];
			while (link != position + 1)
				link = ref this[link - 1].Next;
			link = entry.Next;
		}

		internal void Remove(string key)
		{
			int position = Find(key);
			if (position >= 0) RemoveAt(position);
		}

		internal void RemoveAt(int position)
		{
			Unlink(position);
			int last = --Count;
			if (position != last)
			{
				Unlink(last);
				this[position] = this[last];
				Link(position);
			}
			this[last] = default;
			if (Count == 0)
				Clear();
			else
			{
				if (Count % PageSize == 0)
					_pages.RemoveAt(_pages.Count - 1);
				// После массовых удалений не оставляем таблицу на пиковое число путей.
				// Запас вдвое исключает перестройку при каждом Add/Remove на границе.
				if (_buckets.Length > PageSize && Count <= _buckets.Length / 4)
				{
					Rebuild(Math.Max(PageSize, BucketCount(Count) * 2));
					_pages.TrimExcess();
				}
			}
		}

		internal void RemovePrefix(string prefix)
		{
			int kept = 0;
			for (int i = 0; i < Count; i++)
			{
				if (this[i].Key.StartsWith(prefix))
					continue;
				if (kept != i)
					this[kept] = this[i];
				kept++;
			}
			if (kept == Count)
				return;
			if (kept == 0)
			{
				Clear();
				return;
			}
			Count = kept;
			int pages = (kept - 1) / PageSize + 1;
			_pages.RemoveRange(pages, _pages.Count - pages);
			if (kept % PageSize != 0)
				Array.Clear(_pages[pages - 1], kept % PageSize, _pages[pages - 1].Length - kept % PageSize);
			_lastPrefix = null;
			Rebuild(BucketCount(kept));
		}

		internal void Clear()
		{
			Count = 0;
			_lastPrefix = null;
			_pages.Clear();
			_pages.TrimExcess();
			_buckets = Array.Empty<int>();
		}
	}
}
