using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using FileStorage.Core.Interfaces;
using FileStorage.Core.Helpers;

namespace FileStorage.Core.Entities
{
	/// <summary>
	/// Журнал событий в памяти, сгруппированный по месяцам.
	/// Все обращения к словарю месяцев идут под одной блокировкой: класс используется из нескольких потоков
	/// (запись событий, таймеры Flush/Check, параллельный ClearTtl, чтение журнала).
	/// </summary>
	public sealed partial class EventMessageScope
	{
		private readonly object _sync = new object();

		// Только при построении нового, ещё не опубликованного индекса.
		internal bool Loading { get; set; }
		private EventMessageGroup _loadGroup;
		internal int EstimatedRows;
		private bool _reserved;
		private DateTime _nextMonth;
		private readonly DateTime _created = DateTime.UtcNow;

		private readonly Dictionary<DateTime, EventMessageGroup> _group;

		// Один экземпляр строки на каждый FolderId: у папки много файлов, а при чтении журнала
		// каждая строка файла давала свою копию FolderId.
		private readonly Dictionary<string, string> _folderIds = new Dictionary<string, string>();

		private DateTime _min;

		private DateTime _max;

		private EventMessage _last;
		private (CompactKey Key, DateTime Time, long Size, EventType Type, string Folder)? _lastRow;

		public DateTime _minTime
		{
			get { lock (_sync) { return _min; } }
		}

		public DateTime _maxTime
		{
			get { lock (_sync) { return _max; } }
		}

		public EventMessageScope()
		{
			_min = DateTime.MaxValue;
			_max = DateTime.MinValue;
			_group = new Dictionary<DateTime, EventMessageGroup>();
		}

		public void SetMinMax(DateTime dateTime)
		{
			lock (_sync)
			{
				SetMinMaxInternal(dateTime);
			}
		}

		// Нижняя граница по событиям, без дат файлов журнала и диапазонов запросов.
		internal DateTime EarliestEvent { get; private set; } = DateTime.MaxValue;

		private void TrackEvent(DateTime time)
		{
			if (time < EarliestEvent) EarliestEvent = time;
			SetMinMaxInternal(time);
		}

		private void SetMinMaxInternal(DateTime dateTime)
		{
			if (dateTime >= _min && dateTime <= _max) return;
			if (dateTime > _created && dateTime > DateTime.UtcNow)
				return;
			if (_min > dateTime)
				_min = dateTime;
			if (_max < dateTime)
				_max = dateTime;
		}

		private EventMessageGroup GetOrCreateGroup(DateTime dateTime, int capacity)
		{
			EventMessageGroup eventMessageGroup;
			if (!_group.TryGetValue(dateTime, out eventMessageGroup))
			{
				eventMessageGroup = new EventMessageGroup(dateTime, capacity);
				if (Loading) eventMessageGroup.StartLoading();
				_recovery?.Supply(eventMessageGroup);
				_group.Add(dateTime, eventMessageGroup);
			}
			return eventMessageGroup;
		}

		private string InternFolderId(string folderId)
		{
			if (string.IsNullOrEmpty(folderId))
				return folderId;
			string pooled;
			if (_folderIds.TryGetValue(folderId, out pooled))
				return pooled;
			_folderIds.Add(folderId, folderId);
			return folderId;
		}

		public void Add(EventMessage message) => Add(message, false);

		internal void AddRow(ReadOnlySpan<char> id, CompactKey key, DateTime time, long size, EventType type, string folder)
		{
			if (Loading)
			{
				folder = InternFolderId(folder);
				TrackEvent(time);
				if (_loadGroup == null || time < _loadGroup.Date || time >= _nextMonth)
				{
					var month = GetDateTime(time);
					_loadGroup = GetOrCreateGroup(month, 4);
					_nextMonth = month.Year == 9999 && month.Month == 12 ? DateTime.MaxValue : month.AddMonths(1);
				}
				// Только для первого крупного месяца и только при достаточном числе
				// уникальных записей. Размер массива ключей по-прежнему растёт постранично.
				if (!_reserved && EstimatedRows > 65536 && _loadGroup.LoadCount == 65536)
				{
					_loadGroup.ReserveForLoad(EstimatedRows);
					_reserved = true;
				}
				_loadGroup.LoadRow(id, key, time, size, type, folder);
				_last = null;
				_lastRow = (key, time, size, type, folder);
				return;
			}
			lock (_sync)
			{
				folder = InternFolderId(folder);
				TrackEvent(time);
				GetOrCreateGroup(GetDateTime(time), 4).AddRow(id, key, time, size, type, folder);
				_last = null;
				_lastRow = (key, time, size, type, folder);
			}
		}

		internal void Commit(List<EventMessage> pending)
		{
			lock (_sync)
			{
				foreach (var item in pending)
					if (_group.TryGetValue(GetDateTime(item.Time), out var group))
						group.Commit(item);
			}
		}

		internal void Add(EventMessage message, bool persisted)
		{
			lock (_sync)
			{
				message.FolderId = InternFolderId(message.FolderId);
				TrackEvent(message.Time);
				GetOrCreateGroup(GetDateTime(message.Time), 4).Add(message, persisted);
				_last = message;
			}
		}

		private static DateTime GetDateTime(DateTime time)
		{
			return new DateTime(time.Year, time.Month, 01);
		}

		public void AddRange(IEnumerable<EventMessage> messages)
		{
			var groups = messages.GroupBy(x => GetDateTime(x.Time)).ToList();
			lock (_sync)
			{
				foreach (var g in groups)
				{
					var eventMessageGroup = GetOrCreateGroup(g.Key, g.Count());
					foreach (var message in g)
					{
						message.FolderId = InternFolderId(message.FolderId);
						TrackEvent(message.Time);
						eventMessageGroup.Add(message);
						_last = message;
					}
				}
			}
		}

		public List<EventMessage> GetByDate(DateTime time, int take)
		{
			var result = new List<EventMessage>();
			if (take <= 0)
				return result;

			var date = GetDateTime(time);
			List<EventMessageGroup> groups;
			lock (_sync)
			{
				groups = _group.Where(x => x.Key >= date)
					.OrderBy(x => x.Key)
					.Select(x => x.Value)
					.ToList();
			}

			// Месяцы не пересекаются по времени, поэтому события, взятые по порядку месяцев из отсортированных
			// групп, уже упорядочены. Раньше на каждый вызов перебирались и сортировались все события
			// начиная с нужного месяца, причём под общей блокировкой, останавливавшей запись.
			foreach (var group in groups)
			{
				if (result.Count >= take)
					break;
				group.CopySortedFrom(time, take - result.Count, result);
			}
			return result;
		}

		public List<EventMessage> GetToDate(DateTime time)
		{
			var date = GetDateTime(time);
			lock (_sync)
			{
				var result = new List<EventMessage>();
				foreach (var pair in _group)
					if (pair.Key <= date)
						pair.Value.AppendTo(result, time);
				return result;
			}
		}

		// Только для отсоединённого индекса: после начала очистки запись идёт в новый индекс.
		internal void WriteFresh(StreamWriter writer, DateTime cutoff)
		{
			var month = GetDateTime(cutoff);
			foreach (var pair in _group)
				if (pair.Key >= month) pair.Value.WriteFresh(writer, cutoff);
		}

		internal bool ManyExpired(DateTime cutoff)
		{
			int remaining = TtlFileFilter.Threshold;
			var month = GetDateTime(cutoff);
			foreach (var pair in _group)
				if (pair.Key <= month && pair.Value.CountExpired(cutoff, ref remaining)) return true;
			return false;
		}

		internal IEnumerable<EventMessage> CleanupRows(DateTime cutoff, bool fresh, TtlFileFilter filter = null, bool candidatesOnly = false)
		{
			var month = GetDateTime(cutoff);
			foreach (var pair in _group)
			{
				if (fresh ? pair.Key < month : pair.Key > month)
					continue;
				foreach (var item in pair.Value.CleanupRows(cutoff, fresh, filter, candidatesOnly))
					yield return item;
			}
		}

		internal bool HasFreshSave(string id, DateTime cutoff, string folder = null)
		{
			var month = GetDateTime(cutoff);
			foreach (var pair in _group)
				if (pair.Key >= month && pair.Value.HasFreshSave(id, cutoff, folder))
					return true;
			return false;
		}

		internal bool CanExpire(EventMessage candidate, DateTime cutoff, bool folders)
		{
			if (candidate.Type is EventType.FileDelete or EventType.FileMoveDelete or EventType.Unknown)
				return false;
			if (folders && string.IsNullOrEmpty(candidate.FolderId))
				return false;
			// Внутри месяца уже хранится последняя запись для пары (папка, id).
			// Проверяем также другие папки того же месяца и удаления без папки.
			var month = GetDateTime(candidate.Time);
			foreach (var pair in _group)
				if (pair.Key >= month && pair.Value.Supersedes(candidate, cutoff, folders))
					return false;
			return true;
		}

		public List<EventMessage> GetAll()
		{
			lock (_sync)
			{
				// Список сразу нужного размера и без промежуточных снимков групп. Раньше SelectMany().ToList()
				// наращивал массив удвоением и копировал каждую группу через снимок: несколько больших массивов в LOH.
				var count = 0;
				foreach (var group in _group.Values)
					count += group.EventCount;
				var result = new List<EventMessage>(count);
				foreach (var group in _group.Values)
					group.AppendTo(result);
				return result;
			}
		}

		internal (DateTime Time, long Size, EventType Type)? LatestEntry(string id, string folder = null)
		{
			lock (_sync)
			{
				(DateTime Time, long Size, EventType Type)? latest = null;
				foreach (var group in _group.Values)
				{
					var timestamp = group.LatestEntry(id, folder);
					if (timestamp.HasValue && (!latest.HasValue || timestamp.Value.Time > latest.Value.Time))
						latest = timestamp;
				}
				return latest;
			}
		}

		internal HashSet<string> KnownFolders(string id)
		{
			var latest = new Dictionary<string, EventMessage>();
			lock (_sync)
				foreach (var group in _group.Values)
					group.AddFolders(id, latest);
			return latest.Where(pair => pair.Value.Type == EventType.FileSave).Select(pair => pair.Key).ToHashSet();
		}

		public List<EventMessage> GetByDate(string id)
		{
			var result = new List<EventMessage>();
			lock (_sync)
			{
				foreach (var group in _group.Values)
				{
					var eventM = group.GetById(id);
					if (eventM != null)
						result.Add(eventM);
				}
			}
			return result;
		}

		public EventMessage GetLast()
		{
			lock (_sync)
			{
				if (_last == null && _lastRow is { } row)
					_last = new EventMessage { Id = row.Key.ToString(), Time = row.Time,
						FolderId = row.Folder, Size = row.Size, Type = row.Type };
				return _last;
			}
		}
	}

	/// <summary>
	/// События одного месяца. Хранится последнее событие по каждой паре «папка + id файла»:
	/// при переносе между папками удаление из старой папки и сохранение в новой не перекрывают друг друга.
	/// </summary>
	public sealed partial class EventMessageGroup : IEnumerable<EventMessage>
	{
		private readonly object _sync = new object();
		private readonly CompactIndex<EventValue> _events;
		private int _version;
		private int _extraFolders;
		private SortOrder _sorted;

		// В журнале на диске для обычной записи достаточно полей значения и ссылки
		// на общую строку папки. До Flush сохраняем исходный объект для Rewrite.
		private struct EventValue
		{
			private readonly DateTime Time;
			private readonly long _sizeAndType;
			internal object Detail;

			// Три старших бита хранят тип. Нестандартные значения остаются
			// представимыми без усечения и без изменения формата журнала.
			private const long SizeMask = (1L << 61) - 1;
			private sealed record Extended(long Size, EventType Type, string Folder);
			internal long Size => Detail is EventMessage item ? item.Size : Detail is Extended ext ? ext.Size : _sizeAndType & SizeMask;
			internal EventType Type => Detail is EventMessage item ? item.Type : Detail is Extended ext ? ext.Type : (EventType)((ulong)_sizeAndType >> 61);

			internal EventValue(DateTime time, long size, EventType type, string folder)
			{
				Time = time;
				_sizeAndType = size | ((long)type << 61);
				Detail = (ulong)size <= SizeMask && (uint)type <= 7 ? folder : new Extended(size, type, folder);
			}

			internal EventValue(EventMessage item, bool persisted)
				: this(item.Time, item.Size, item.Type, item.FolderId)
			{
				if (!persisted) Detail = item;
			}

			internal string Folder => Detail is EventMessage item ? item.FolderId : Detail is Extended ext ? ext.Folder : (string)Detail;
			internal DateTime Timestamp => Detail is EventMessage item ? item.Time : Time;

			internal EventMessage Read(in CompactKey key) => Detail as EventMessage ?? new EventMessage
			{
				Id = key.ToString(), FolderId = Folder, Time = Time, Type = Type, Size = Size
			};
		}

		public EventMessageGroup(DateTime date, int capacity = 100)
		{
			_events = new CompactIndex<EventValue>(capacity);
			Date = date;
		}

		public DateTime Date { get; private set; }

		public void Add(EventMessage eventMessage) => Add(eventMessage, false);

		internal void AddRow(ReadOnlySpan<char> id, CompactKey key, DateTime time, long size, EventType type, string folder)
		{
			lock (_sync) LoadRow(id, key, time, size, type, folder);
		}

		internal int LoadCount => _events.Count;
		internal void ReserveForLoad(int count) => _events.ReserveForLoad(count);

		internal void LoadRow(ReadOnlySpan<char> id, CompactKey key, DateTime time, long size, EventType type, string folder)
		{
			if (_snapshotCount != 0) Preserve(id);
			ref var entry = ref _events.GetOrAddId(id, key, out bool added);
			var value = new EventValue(time, size, type, folder);
			if (added)
			{
				entry.Value = value;
				_sorted = null;
				_version++;
			}
			else Store(ref entry, false, value);
		}

		internal void Add(EventMessage item, bool persisted)
		{
			lock (_sync)
			{
				if (_snapshotCount != 0) Preserve(item.Id);
				ref var entry = ref _events.GetOrAdd(item.Id, out bool added);
				Store(ref entry, added, new EventValue(item, persisted));
			}
		}

		private void Store(ref CompactIndex<EventValue>.Entry entry, bool added, EventValue next)
		{
			_sorted = null;
			_version++;
			ref var value = ref entry.Value;
			var folder = next.Folder ?? string.Empty;
			if (added || folder.Length == 0)
			{
				if (value.Detail is Dictionary<string, EventMessage> previous)
					_extraFolders -= previous.Count - 1;
				value = next;
				return;
			}

			if (value.Detail is Dictionary<string, EventMessage> folders)
			{
				var item = next.Read(entry.Key);
				if (folders.TryAdd(folder, item))
					_extraFolders++;
				else
					folders[folder] = item;
				return;
			}

			var oldFolder = value.Folder ?? string.Empty;
			if (oldFolder == folder)
			{
				value = next;
				return;
			}
			// Только при совпадении id в разных папках нужны отдельные объекты.
			value.Detail = new Dictionary<string, EventMessage>(2)
			{
				[oldFolder] = value.Read(entry.Key),
				[folder] = next.Read(entry.Key)
			};
			_extraFolders++;
		}

		internal void Commit(EventMessage item)
		{
			lock (_sync)
			{
				int position = _events.Find(item.Id);
				if (position < 0)
					return;
				ref var value = ref _events[position].Value;
				if (ReferenceEquals(value.Detail, item))
					value = new EventValue(item, true);
			}
		}

		public void AddRange(IEnumerable<EventMessage> eventMessages)
		{
			foreach (var item in eventMessages)
				Add(item);
		}

		/// <summary>Число уникальных id за месяц.</summary>
		public int Count { get { lock (_sync) return _events.Count; } }

		internal int EventCount { get { lock (_sync) return _events.Count + _extraFolders; } }

		internal void AppendTo(List<EventMessage> result, DateTime? before = null)
		{
			lock (_sync)
			{
				for (int i = 0; i < _events.Count; i++)
				{
					ref var entry = ref _events[i];
					if (entry.Value.Detail is Dictionary<string, EventMessage> folders)
					{
						foreach (var item in folders.Values)
							if (!before.HasValue || item.Time < before.Value)
								result.Add(item);
					}
					else if (!before.HasValue || entry.Value.Timestamp < before.Value)
						result.Add(entry.Value.Read(entry.Key));
				}
			}
		}

		internal bool CountExpired(DateTime cutoff, ref int remaining)
		{
			for (int i = 0; i < _events.Count; i++)
			{
				ref var value = ref _events[i].Value;
				if (value.Detail is not Dictionary<string, EventMessage> && value.Timestamp <= cutoff &&
					value.Type == EventType.FileSave && --remaining == 0) return true;
			}
			return false;
		}

		internal void WriteFresh(StreamWriter writer, DateTime cutoff)
		{
			Span<char> id = stackalloc char[40];
			for (int i = 0; i < _events.Count; i++)
			{
				ref var entry = ref _events[i];
				ref var value = ref entry.Value;
				if (value.Detail is Dictionary<string, EventMessage> folders)
				{
					foreach (var item in folders.Values)
						if (item.Time > cutoff) FileStorageLog.WriteLine(writer, item);
				}
				else if (value.Timestamp > cutoff)
				{
					if (entry.Key.TryWriteId(id))
						FileStorageLog.WriteRow(writer, id, value.Folder, value.Timestamp, value.Type, value.Size);
					else
						FileStorageLog.WriteLine(writer, value.Read(entry.Key));
				}
			}
		}

		internal IEnumerable<EventMessage> CleanupRows(DateTime cutoff, bool fresh, TtlFileFilter filter = null, bool candidatesOnly = false)
		{
			for (int i = 0; i < _events.Count; i++)
			{
				var entry = _events[i];
				if (filter != null && !filter.MayExist(entry.Key)) continue;
				if (entry.Value.Detail is Dictionary<string, EventMessage> folders)
				{
					foreach (var item in folders.Values)
						if ((item.Time > cutoff) == fresh)
							yield return item;
				}
				else if ((entry.Value.Timestamp > cutoff) == fresh &&
					(!candidatesOnly || entry.Value.Type is not (EventType.FileDelete or EventType.FileMoveDelete or EventType.Unknown)))
					yield return entry.Value.Read(entry.Key);
			}
		}

		internal bool HasFreshSave(string id, DateTime cutoff, string folder = null)
		{
			int index = _events.Find(id);
			if (index < 0)
				return false;
			ref var value = ref _events[index].Value;
			if (value.Detail is Dictionary<string, EventMessage> folders)
			{
				foreach (var item in folders.Values)
					if ((folder == null || string.IsNullOrEmpty(item.FolderId) || folder == item.FolderId) &&
						item.Type == EventType.FileSave && item.Time > cutoff)
						return true;
				return false;
			}
			return (folder == null || string.IsNullOrEmpty(value.Folder) || folder == value.Folder) &&
				value.Type == EventType.FileSave && value.Timestamp > cutoff;
		}

		internal bool Supersedes(EventMessage candidate, DateTime cutoff, bool folders)
		{
			int index = _events.Find(candidate.Id);
			if (index < 0)
				return false;

			bool Matches(string folder, EventType type, DateTime time)
			{
				bool deleted = type is EventType.FileDelete or EventType.FileMoveDelete;
				if (folders && folder != candidate.FolderId && !(deleted && string.IsNullOrEmpty(folder)))
					return false;
				if (time <= candidate.Time)
					return !folders && deleted && time == candidate.Time;
				return deleted || type == EventType.FileSave || (type != EventType.Unknown && time <= cutoff);
			}

			ref var value = ref _events[index].Value;
			if (value.Detail is Dictionary<string, EventMessage> multiple)
			{
				foreach (var item in multiple.Values)
					if (Matches(item.FolderId, item.Type, item.Time))
						return true;
				return false;
			}
			return Matches(value.Folder, value.Type, value.Timestamp);
		}

		private static EventMessage Latest(Dictionary<string, EventMessage> folders)
		{
			EventMessage latest = null;
			foreach (var item in folders.Values)
				if (latest == null || item.Time >= latest.Time)
					latest = item;
			return latest;
		}

		internal (DateTime Time, long Size, EventType Type)? LatestEntry(string id, string folder = null)
		{
			lock (_sync)
			{
				int index = _events.Find(id);
				if (index < 0)
					return null;
				ref var value = ref _events[index].Value;
				if (value.Detail is Dictionary<string, EventMessage> folders)
				{
					var item = folder == null ? Latest(folders) : folders.GetValueOrDefault(folder);
					return item == null ? null : (item.Time, item.Size, item.Type);
				}
				return folder == null || folder == (value.Folder ?? string.Empty)
					? (value.Timestamp, value.Size, value.Type) : null;
			}
		}

		internal void AddFolders(string id, Dictionary<string, EventMessage> result)
		{
			void Remember(EventMessage item)
			{
				if (!string.IsNullOrEmpty(item.FolderId) &&
					(!result.TryGetValue(item.FolderId, out var stored) || item.Time >= stored.Time))
					result[item.FolderId] = item;
			}

			lock (_sync)
			{
				int index = _events.Find(id);
				if (index < 0) return;
				ref var value = ref _events[index].Value;
				if (value.Detail is Dictionary<string, EventMessage> folders)
				{
					foreach (var item in folders.Values) Remember(item);
				}
				else Remember(value.Read(_events[index].Key));
			}
		}

		public EventMessage GetById(string id)
		{
			lock (_sync)
			{
				int index = _events.Find(id);
				if (index < 0)
					return null;
				ref var entry = ref _events[index];
				return entry.Value.Detail is Dictionary<string, EventMessage> folders
					? Latest(folders) : entry.Value.Read(entry.Key);
			}
		}

		// Обычные события адресуются позицией в индексе. Отрицательные номера
		// указывают на отдельные записи для id с несколькими папками.
		private sealed class SortOrder
		{
			internal readonly int[] Positions;
			internal readonly List<EventMessage> Multiple = new();

			internal SortOrder(int count) => Positions = new int[count];
		}

		private SortOrder CaptureOrder(out DateTime[] times)
		{
			var order = new SortOrder(_events.Count + _extraFolders);
			times = new DateTime[order.Positions.Length];
			int next = 0;
			for (int i = 0; i < _events.Count; i++)
			{
				ref var value = ref _events[i].Value;
				if (value.Detail is Dictionary<string, EventMessage> folders)
				{
					foreach (var item in folders.Values)
					{
						order.Multiple.Add(item);
						order.Positions[next] = -order.Multiple.Count;
						times[next++] = item.Time;
					}
				}
				else
				{
					order.Positions[next] = i;
					times[next++] = value.Timestamp;
				}
			}
			return order;
		}

		internal void CopySortedFrom(DateTime time, int count, List<EventMessage> result)
		{
			int version;
			SortOrder order;
			DateTime[] times;
			lock (_sync)
			{
				if (_sorted != null)
				{
					CopyPage(_sorted, time, count, result);
					return;
				}
				version = _version;
				order = CaptureOrder(out times);
			}

			Array.Sort(times, order.Positions);
			lock (_sync)
			{
				// При записи во время сортировки позиции могли получить другие значения.
				// Повторяем один раз под блокировкой, чтобы не зациклиться при потоке записей.
				if (_sorted == null && version != _version)
				{
					order = CaptureOrder(out times);
					Array.Sort(times, order.Positions);
				}
				_sorted ??= order;
				CopyPage(_sorted, time, count, result);
			}
		}

		private void CopyPage(SortOrder order, DateTime time, int count, List<EventMessage> result)
		{
			int low = 0, high = order.Positions.Length;
			while (low < high)
			{
				int middle = low + (high - low) / 2;
				int position = order.Positions[middle];
				var timestamp = position < 0 ? order.Multiple[~position].Time : _events[position].Value.Timestamp;
				if (timestamp < time)
					low = middle + 1;
				else
					high = middle;
			}
			for (int i = low; i < order.Positions.Length && count > 0; i++, count--)
			{
				int position = order.Positions[i];
				if (position < 0)
					result.Add(order.Multiple[~position]);
				else
				{
					ref var entry = ref _events[position];
					result.Add(entry.Value.Read(entry.Key));
				}
			}
		}

		public IEnumerator<EventMessage> GetEnumerator()
		{
			var snapshot = new List<EventMessage>(EventCount);
			AppendTo(snapshot);
			return snapshot.GetEnumerator();
		}

		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}
	public sealed class EventMessage
	{
		public string FolderId { get; set; }

		public string Id { get; set; }

		public DateTime Time { get; set; }

		public EventType Type { get; set; }

		public long Size { get; set; }
	}
}
