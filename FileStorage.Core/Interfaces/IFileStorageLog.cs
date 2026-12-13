using FileStorage.Core.Entities;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using File = System.IO.File;

namespace FileStorage.Core.Interfaces
{
	public enum EventType
	{
		Unknown = 0,
		FileSave = 1,
		FileLoad = 2,
		FileDelete = 3,
		FileMoveDelete = 4,
	}



	public interface IFileStorageLog : IDisposable
	{
		List<EventMessage> GetAll();
		void Rewrite(List<EventMessage> eventMessages, DateTime time);
		void Write(EventType type, string fileId, long size, string folderId = null);

		void Write(EventMessage eventMessage);

		void Flush();

		List<EventMessage> GetChangedIds(DateTime time, int take);

		EventMessage GetLast();

		bool IsExists(string id);

		DateTime? GetDateById(string id);

		void Refresh(DateTime time);

		List<EventMessage> GetChangesToIds(DateTime time);

		void Clear();
	}

	internal class FileInfoLocal
	{
		public string FileName { get; set; }

		public DateTime LastWriteTimeUtc { get; set; }

		/// <summary>
		/// Позиция в байтах после последней прочитанной полной строки
		/// </summary>
		public long Position { get; set; }
	}

	public class FileStorageLog : IFileStorageLog
	{
		private readonly List<EventMessage> _newEvents;

		private volatile EventMessageScope _scope;

		private readonly object _syncSave = new object();
		private readonly string _rootDirectory;

		private readonly ILocalLogger _logger;

		private bool _disposed;

		private List<FileInfoLocal> _files;

		public FileStorageLog(string rootDirectory)
			: this(rootDirectory, null)
		{
		}

		public FileStorageLog(string rootDirectory, ILocalLogger logger)
		{
			_rootDirectory = rootDirectory;
			_logger = logger;
			_newEvents = new List<EventMessage>();
			Reinit();

			LogMaintenance.Register(this);
		}

		private void Reinit()
		{
			Directory.CreateDirectory(GetRootLogDir());
			Reload();
		}

		/// <summary>
		/// Файлы журнала (Log/yyyyMM/yyyyMM.log) с месяцем, к которому они относятся, по возрастанию месяца
		/// </summary>
		private List<KeyValuePair<DateTime, string>> GetLogFiles()
		{
			var result = new List<KeyValuePair<DateTime, string>>();
			var rootLogDir = GetRootLogDir();
			if (!Directory.Exists(rootLogDir))
				return result;

			var regex = new Regex("(?<y>\\d{4})(?<m>\\d{2})\\.log");
			foreach (var file in Directory.GetFiles(rootLogDir, "*.log", SearchOption.AllDirectories))
			{
				var match = regex.Match(Path.GetFileName(file));
				if (!match.Success)
					continue;
				var year = int.Parse(match.Groups["y"].Value);
				var month = int.Parse(match.Groups["m"].Value);
				var date = new DateTime(year, month, 1, 0, 0, 0, 0, DateTimeKind.Utc);
				result.Add(new KeyValuePair<DateTime, string>(date, file));
			}
			return result.OrderBy(x => x.Key).ToList();
		}

		/// <summary>
		/// Отменяет фоновое обслуживание и сохраняет оставшиеся события
		/// </summary>
		public void Dispose()
		{
			LogMaintenance.Unregister(this);
			lock (_syncSave)
			{
				_disposed = true;
				Flush();
			}
		}

		public void Write(EventType type, string fileId, long size, string folderId)
		{
			var dateTime = DateTime.UtcNow;
			Write(new EventMessage()
			{
				Time = dateTime,
				Id = fileId,
				FolderId = folderId,
				Type = type,
				Size = size
			});
		}
		public void Rewrite(List<EventMessage> eventMessages, DateTime time)
		{
			var rootLogDir = GetRootLogDir();
			lock (_syncSave)
			{
				var files = Directory.Exists(rootLogDir)
					? Directory.GetFiles(rootLogDir, "*.log", SearchOption.AllDirectories)
					: Array.Empty<string>();
				foreach (var file in files)
				{
					File.Move(file, $"{file}_{Guid.NewGuid()}.old");
				}

				// События, ещё не сброшенные на диск (например, удаления из ClearTtl), сохраняем в новый журнал.
				// Часть из них уже есть в eventMessages (это снимок журнала); множество строим только по _newEvents.
				// Раньше Distinct строил множество из всех событий журнала, а ToList делал ещё одну полную копию.
				var pending = new HashSet<EventMessage>(_newEvents);
				foreach (var eventMessage in eventMessages)
					pending.Remove(eventMessage);
				var notSaved = new List<EventMessage>(pending.Count);
				foreach (var eventMessage in _newEvents)
				{
					if (pending.Remove(eventMessage))
						notSaved.Add(eventMessage);
				}
				_newEvents.Clear();

				// Сбрасываем состояние: иначе новый файл с тем же именем не загрузится (он уже есть в _files),
				// а в памяти останутся записи об удалённых файлах.
				_files.Clear();
				_scope = new EventMessageScope();

				if (eventMessages.Count > 0)
					Save(eventMessages, DateTime.UtcNow);
				if (notSaved.Count > 0)
					Save(notSaved, DateTime.UtcNow);
				Reinit();
			}
		}
		public void Write(EventMessage eventMessage)
		{
			lock (_syncSave)
			{
				_newEvents.Add(eventMessage);
				_scope.Add(eventMessage);
			}
		}

		public void Flush()
		{
			lock (_syncSave)
			{
				if (_newEvents.Any())
				{
					Save(_newEvents, DateTime.UtcNow, trackAppend: true);
					_newEvents.Clear();
					if (_newEvents.Capacity > 8192)
						_newEvents.TrimExcess();
				}
			}
		}

		private void Check()
		{
			lock (_syncSave)
			{
				foreach (var file in _files)
				{
					var info = new FileInfo(file.FileName);
					if (!info.Exists)
						continue;
					if (info.Length == file.Position && info.LastWriteTimeUtc == file.LastWriteTimeUtc)
						continue;

					if (info.Length <= file.Position)
					{
						// После усечения или замены прежние записи могут исчезнуть.
						// Собираем новый индекс отдельно и сохраняем несброшенные события.
						Reload();
						return;
					}

					var events = LoadFromFile(file);
					if (events.Count != 0)
						_scope.AddRange(events);
					file.LastWriteTimeUtc = info.LastWriteTimeUtc;
				}
			}
		}

		private void Reload()
		{
			var scope = new EventMessageScope();
			var files = new List<FileInfoLocal>();
			foreach (var log in GetLogFiles())
			{
				var file = new FileInfoLocal { FileName = log.Value, LastWriteTimeUtc = File.GetLastWriteTimeUtc(log.Value) };
				scope.SetMinMax(log.Key);
				scope.AddRange(LoadFromFile(file));
				files.Add(file);
			}
			scope.AddRange(_newEvents);
			_files = files;
			_scope = scope;
		}

		private void Save(List<EventMessage> items, DateTime date, bool trackAppend = false)
		{
			var fileName = GetFileName(date);
			Directory.CreateDirectory(Path.GetDirectoryName(fileName));
			long start, end;
			using (var stream = new FileStream(fileName, FileMode.Append, FileAccess.Write, FileShare.Read))
			{
				start = stream.Position;
				using (var writer = new StreamWriter(stream, Encoding.UTF8, 4096, leaveOpen: true))
				{
					foreach (var item in items)
						writer.WriteLine($"{item.Time.ToString("O", CultureInfo.InvariantCulture)};{Escape(item.Id)};{Escape(item.FolderId)};{(int)item.Type};{item.Size.ToString(CultureInfo.InvariantCulture)}");
				}
				end = stream.Position;
			}

			if (!trackAppend)
				return;

			// Write уже добавил события в индекс. Не пропускаем чужие дописывания между проверками.
			var file = _files.FirstOrDefault(x => x.FileName == fileName);
			if (file == null)
			{
				file = new FileInfoLocal { FileName = fileName };
				_files.Add(file);
			}
			if (file != null && file.Position == start)
			{
				file.Position = end;
				file.LastWriteTimeUtc = File.GetLastWriteTimeUtc(fileName);
			}
		}

		private List<EventMessage> LoadFromFile(DateTime time)
		{
			var list = new List<EventMessage>();
			// Журналы помесячные: загружаем все файлы начиная с месяца time включительно.
			// Раньше перебор шёл по дням начиная с time + 1 день: журнал месяца time мог пропуститься,
			// а для DateTime.MinValue выходило около 740 тыс. итераций.
			var fromMonth = new DateTime(time.Year, time.Month, 1, 0, 0, 0, DateTimeKind.Utc);
			foreach (var logFile in GetLogFiles())
			{
				if (logFile.Key >= fromMonth)
				{
					AddFile(logFile.Value, logFile.Key, list);
				}
			}
			_scope.SetMinMax(time);
			return list;
		}

		private void AddFile(string fileName, DateTime dateTime, List<EventMessage> list)
		{
			var fileInfo = new FileInfo(fileName);
			if (fileInfo.Exists && _files.All(x => x.FileName != fileName))
			{
				_scope.SetMinMax(dateTime);

				var fileInfoLocal = new FileInfoLocal()
				{
					FileName = fileName,
					LastWriteTimeUtc = fileInfo.LastWriteTimeUtc
				};
				list.AddRange(LoadFromFile(fileInfoLocal));

				_files.Add(fileInfoLocal);
			}
		}

		private const int ReadBufferSize = 64 * 1024;

		private static readonly byte[] Utf8Preamble = Encoding.UTF8.GetPreamble();

		/// <summary>
		/// Читает строки журнала с сохранённой позиции до конца файла. Раньше файл каждый раз читался с начала,
		/// а уже прочитанные строки пропускались по счётчику: раз в минуту весь месячный журнал читался
		/// с диска и разбивался на строки. Неполная последняя строка (журнал дописывается) остаётся до следующего чтения.
		/// </summary>
		private static List<EventMessage> LoadFromFile(FileInfoLocal fileInfoLocal)
		{
			var list = new List<EventMessage>();
			using (var fileStream = new FileStream(fileInfoLocal.FileName, FileMode.Open, FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete, ReadBufferSize))
			{
				long position = fileStream.Length < fileInfoLocal.Position ? 0 : fileInfoLocal.Position;
				fileStream.Position = position;
				var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
				try
				{
					var count = 0;
					int read;
					while ((read = fileStream.Read(buffer, count, buffer.Length - count)) > 0)
					{
						count += read;
						var start = 0;
						int end;
						while ((end = Array.IndexOf(buffer, (byte)'\n', start, count - start)) >= 0)
						{
							ParseLine(buffer, start, end - start, position + start == 0, list);
							start = end + 1;
						}

						position += start;
						count -= start;
						if (count > 0 && start > 0)
							Buffer.BlockCopy(buffer, start, buffer, 0, count);
						// строка длиннее буфера
						if (count == buffer.Length)
						{
							var larger = ArrayPool<byte>.Shared.Rent(checked(buffer.Length * 2));
							Buffer.BlockCopy(buffer, 0, larger, 0, count);
							ArrayPool<byte>.Shared.Return(buffer);
							buffer = larger;
						}
					}
					fileInfoLocal.Position = position;
				}
				finally
				{
					ArrayPool<byte>.Shared.Return(buffer);
				}
			}
			return list;
		}

		private static void ParseLine(byte[] buffer, int offset, int length, bool isFileStart, List<EventMessage> list)
		{
			if (isFileStart && length >= Utf8Preamble.Length
				&& buffer.AsSpan(offset, Utf8Preamble.Length).SequenceEqual(Utf8Preamble))
			{
				offset += Utf8Preamble.Length;
				length -= Utf8Preamble.Length;
			}
			if (length > 0 && buffer[offset + length - 1] == (byte)'\r')
				length--;
			if (length <= 0)
				return;

			var data = Encoding.UTF8.GetString(buffer, offset, length).Split(';');
			if (data.Length >= 3)
			{
				var eventMessage = new EventMessage();
				if (Parse(data, eventMessage))
					list.Add(eventMessage);
			}
		}

		private static bool Parse(string[] data, EventMessage eventMessage)
		{
			bool isParsed = true;
			DateTime date;
			// Новые записи — в формате ISO 8601 с признаком UTC. Старые писались в формате текущей культуры,
			// их разбираем как раньше.
			if (DateTime.TryParse(data[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out date)
				&& date.Kind == DateTimeKind.Utc)
			{
				eventMessage.Time = date;
			}
			else if (DateTime.TryParse(data[0], out date))
			{
				eventMessage.Time = new DateTime(date.Ticks, DateTimeKind.Utc);
			}
			else
			{
				isParsed = false;
			}
			eventMessage.Id = Unescape(data[1]);
			var index = 2;
			if (data.Length > 4)
			{
				eventMessage.FolderId = Unescape(data[2]);
				index = 3;
			}

			int type = 0;
			if (int.TryParse(data[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out type))
			{
				eventMessage.Type = (EventType)type;
			}
			else
			{
				isParsed = false;
			}
			if (data.Length > index + 1)
			{
				long size;
				if (long.TryParse(data[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out size))
				{
					eventMessage.Size = size;
				}
			}
			return isParsed;
		}

		private static readonly char[] EscapedChars = { '%', ';', '\r', '\n' };

		/// <summary>
		/// Экранирует символы, которые ломают строку журнала (разделитель ';' и переводы строк)
		/// </summary>
		private static string Escape(string value)
		{
			if (string.IsNullOrEmpty(value) || value.IndexOfAny(EscapedChars) < 0)
				return value;
			return value.Replace("%", "%25").Replace(";", "%3B").Replace("\r", "%0D").Replace("\n", "%0A");
		}

		private static string Unescape(string value)
		{
			if (string.IsNullOrEmpty(value) || value.IndexOf('%') < 0)
				return value;
			return value.Replace("%3B", ";").Replace("%0D", "\r").Replace("%0A", "\n").Replace("%25", "%");
		}

		internal void Maintain()
		{
			lock (_syncSave)
			{
				if (_disposed)
					return;
				try { Flush(); }
				catch (Exception ex) { LogError(ex); }
				try { Check(); }
				catch (Exception ex) { LogError(ex); }
			}
		}

		private void LogError(Exception exception)
		{
			var message = $"FileStorageLog {_rootDirectory}: background operation failed";
			if (_logger != null)
			{
				_logger.Error(message, exception);
			}
			else
			{
				System.Diagnostics.Trace.TraceError($"{message}: {exception}");
			}
		}

		public string GetRootLogDir()
		{
			return Path.Combine(_rootDirectory, "Log");
		}

		private string GetFileName(DateTime dateTime)
		{
			var dateStr = dateTime.ToString("yyyyMM");
			var directory = Path.Combine(GetRootLogDir(), dateStr);

			var fileName = Path.Combine(directory, $"{dateStr}.log");
			return fileName;
		}

		public List<EventMessage> GetChangedIds(DateTime time, int take)
		{
			Refresh(time);
			return _scope.GetByDate(time, take);
		}

		public List<EventMessage> GetChangesToIds(DateTime time)
		{
			Refresh(time);
			return _scope.GetToDate(time);
		}
		public List<EventMessage> GetAll()
		{
			Refresh(DateTime.UtcNow);
			return _scope.GetAll();
		}
		public void Clear()
		{
			lock (_syncSave)
			{
				_newEvents.Clear();
				_files.Clear();
			}
		}

		public bool IsExists(string id)
		{
			var values = _scope.GetByDate(id);
			if (values.Any())
				return true;
			return false;
		}

		public DateTime? GetDateById(string id)
		{
			var values = _scope.GetByDate(id);
			if (!values.Any())
				return null;
			return values.OrderBy(x => x.Time).Last().Time;
		}

		public void Refresh(DateTime time)
		{
			if ((_scope._minTime > time || time > _scope._maxTime) && time <= DateTime.UtcNow)
			{
				lock (_syncSave)
				{
					if ((_scope._minTime > time || time > _scope._maxTime) && time <= DateTime.UtcNow)
					{
						var events = LoadFromFile(time);
						if (events.Any())
						{
							_scope.AddRange(events);
						}
					}
				}
			}
		}

		public EventMessage GetLast()
		{
			return _scope.GetLast();
		}
	}
}
