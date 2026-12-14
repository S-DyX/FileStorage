using FileStorage.Core.Interfaces;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FileStorage.Core.Entities
{
	public sealed partial class EventMessageScope
	{
		// Границы и список месяцев фиксируются под _syncSave до продолжения записи.
		internal sealed class Snapshot : IDisposable
		{
			private readonly EventMessageGroup[] _groups;
			private readonly byte[] _header;

			internal Snapshot(EventMessageScope scope)
			{
				using var header = new MemoryStream();
				using (var writer = new BinaryWriter(header)) scope.WriteHeader(writer);
				_header = header.ToArray();
				_groups = scope._group.Values.ToArray();
				foreach (var group in _groups) group.BeginSnapshot();
			}

			internal void Write(BinaryWriter writer)
			{
				writer.Write(_header);
				foreach (var group in _groups) group.WriteSnapshot(writer);
			}

			public void Dispose()
			{
				foreach (var group in _groups) group.EndSnapshot();
			}
		}

		private void WriteHeader(BinaryWriter writer)
		{
			writer.Write(_min.ToBinary());
			writer.Write(_max.ToBinary());
			writer.Write(EarliestEvent.ToBinary());
			var last = GetLast();
			writer.Write(last != null);
			if (last != null)
			{
				writer.Write(last.Id);
				writer.Write(last.FolderId ?? string.Empty);
				writer.Write(last.Time.ToBinary());
				writer.Write((int)last.Type);
				writer.Write(last.Size);
			}
			writer.Write(_group.Count);
		}

		private EventMessageGroup.RecoveryPages _recovery;

		internal EventMessageScope RestartLoading()
		{
			var pages = new EventMessageGroup.RecoveryPages();
			foreach (var group in _group.Values) pages.Collect(group);
			return new EventMessageScope { Loading = true, _recovery = pages };
		}

		internal void FinishLoading()
		{
			Loading = false;
			foreach (var group in _group.Values) group.FinishLoading();
			_recovery = null;
		}

		internal void ReadSnapshot(BinaryReader reader, long length)
		{
			_min = DateTime.FromBinary(reader.ReadInt64());
			_max = DateTime.FromBinary(reader.ReadInt64());
			EarliestEvent = DateTime.FromBinary(reader.ReadInt64());
			if (reader.ReadBoolean())
				_last = new EventMessage
				{
					Id = reader.ReadString(), FolderId = reader.ReadString(),
					Time = DateTime.FromBinary(reader.ReadInt64()), Type = (EventType)reader.ReadInt32(),
					Size = reader.ReadInt64()
				};
			int groups = reader.ReadInt32();
			if ((uint)groups > 9999 * 12) throw new InvalidDataException();
			for (int i = 0; i < groups; i++)
			{
				var month = new DateTime(reader.ReadInt64());
				int count = reader.ReadInt32();
				if (count < 0 || count > length / 23)
					throw new InvalidDataException();
				length -= (long)count * 23;
				var group = new EventMessageGroup(month, count);
				_group.Add(month, group);
				group.ReadSnapshot(reader, count, InternFolderId);
			}
		}
	}

	public sealed partial class EventMessageGroup
	{
		internal sealed class RecoveryPages
		{
			private readonly Stack<CompactIndex<EventValue>.Entry[]> _pages = new();
			internal void Collect(EventMessageGroup group) => group._events.RecycleInto(_pages);
			internal void Supply(EventMessageGroup group) => group._events.Reuse(_pages);
		}

		internal void StartLoading() => _events.StartLoading();

		internal void FinishLoading()
		{
			_events.FinishLoading();
			_events.Reuse(null);
		}

		private int _snapshotCount;
		private int _copied;
		private Dictionary<int, EventValue> _original;

		internal void BeginSnapshot()
		{
			lock (_sync) _snapshotCount = _events.Count;
		}

		internal void EndSnapshot()
		{
			lock (_sync)
			{
				_snapshotCount = _copied = 0;
				_original = null;
			}
		}

		// Позиции в группе стабильны: добавление только расширяет таблицу.
		// Словарь папок изменяется на месте, поэтому отделяем его от снимка.
		private void Preserve(ReadOnlySpan<char> id)
		{
			int position = _events.Find(id);
			if (position < 0 || position >= _snapshotCount) return;
			ref var value = ref _events[position].Value;
			if (position >= _copied)
			{
				_original ??= new Dictionary<int, EventValue>();
				if (!_original.TryAdd(position, value)) return;
			}
			if (value.Detail is Dictionary<string, EventMessage> folders)
				value.Detail = new Dictionary<string, EventMessage>(folders);
		}

		internal void WriteSnapshot(BinaryWriter writer)
		{
			writer.Write(Date.Ticks);
			writer.Write(_snapshotCount);
			var batch = new CompactIndex<EventValue>.Entry[Math.Min(256, _snapshotCount)];
			for (int start = 0; start < _snapshotCount; start += batch.Length)
			{
				int length = Math.Min(batch.Length, _snapshotCount - start);
				lock (_sync)
				{
					for (int j = 0; j < length; j++)
					{
						int index = start + j;
						batch[j] = _events[index];
						if (_original != null && _original.Remove(index, out var saved))
							batch[j].Value = saved;
					}
					_copied = start + length;
				}
				WriteBatch(writer, batch.AsSpan(0, length));
			}
		}

		private static void WriteBatch(BinaryWriter writer, Span<CompactIndex<EventValue>.Entry> batch)
		{
			foreach (ref var entry in batch)
			{
				ref var value = ref entry.Value;
				// Обычный FileSave без папки: после 20 байт ключа идут только время и размер.
				if (entry.Key.WriteId(writer, value.Detail is not Dictionary<string, EventMessage> &&
					value.Type == EventType.FileSave && string.IsNullOrEmpty(value.Folder)))
				{
					writer.Write(value.Timestamp.ToBinary());
					writer.Write(value.Size);
					continue;
				}
				if (value.Detail is Dictionary<string, EventMessage> folders)
				{
					writer.Write7BitEncodedInt(folders.Count);
					foreach (var item in folders.Values)
						WriteValue(writer, item.Time, item.Type, item.Size, item.FolderId);
				}
				else
				{
					writer.Write7BitEncodedInt(1);
					WriteValue(writer, value.Timestamp, value.Type, value.Size, value.Folder);
				}
			}
		}

		private static void WriteValue(BinaryWriter writer, DateTime time, EventType type, long size, string folder)
		{
			writer.Write(time.ToBinary());
			writer.Write((int)type);
			writer.Write(size);
			writer.Write(folder ?? string.Empty);
		}

		internal void ReadSnapshot(BinaryReader reader, int count, Func<string, string> intern)
		{
			Span<char> buffer = stackalloc char[40];
			Span<byte> row = stackalloc byte[36];
			for (int i = 0; i < count; i++)
			{
				var key = CompactKey.ReadId(reader, buffer, row, out int hash, out bool plain);
				ref var entry = ref _events.Insert(key, hash);
				if (plain)
				{
					entry.Value = new EventValue(DateTime.FromBinary(BinaryPrimitives.ReadInt64LittleEndian(row.Slice(20))),
						BinaryPrimitives.ReadInt64LittleEndian(row.Slice(28)), EventType.FileSave, string.Empty);
					continue;
				}
				int folders = reader.Read7BitEncodedInt();
				if (folders < 1) throw new InvalidDataException();
				for (int j = 0; j < folders; j++)
				{
					var time = DateTime.FromBinary(reader.ReadInt64());
					var type = (EventType)reader.ReadInt32();
					long size = reader.ReadInt64();
					var folder = reader.ReadString();
					var value = new EventValue(time, size, type, folder.Length == 0 ? folder : intern(folder));
					if (j == 0) entry.Value = value;
					else Store(ref entry, false, value);
				}
			}
		}
	}
}
