using FileStorage.Core.Entities;
using System;
using System.Buffers;
using System.Buffers.Text;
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

	public partial class FileStorageLog : IFileStorageLog
	{
		private readonly List<EventMessage> _newEvents;

		private EventMessageScope _scope;
		private bool _suspended;
		private int _batches;
		private long _lastQuery;
		private const int FlushThreshold = 4096;
		private const long IndexIdleMilliseconds = 5 * 60 * 1000;

		private readonly object _syncSave = new object();
		private readonly string _rootDirectory;

		private readonly ILocalLogger _logger;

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
			Directory.CreateDirectory(GetRootLogDir());
			LogMaintenance.Register(this);
		}

		// Вытеснение не закрывает выданный объект. Старые ссылки могут продолжать работу.
		internal void Suspend()
		{
			lock (_syncSave)
			{
				if (_batches == 0)
					Unload();
				_suspended = true;
			}
		}

		internal void Resume()
		{
			lock (_syncSave)
			{
				_suspended = false;
				LogMaintenance.Register(this);
			}
		}

		private void Unload(bool closing = false)
		{
			FlushOrRetry();
			SaveSnapshot(closing);
			_scope = null;
			_files = null;
			_newEvents.TrimExcess();
			LogMaintenance.Unregister(this);
		}

		private void FlushOrRetry()
		{
			try
			{
				Flush();
			}
			catch
			{
				// Даже при записи через старую ссылку очередь должна дожить до повтора.
				LogMaintenance.Register(this);
				throw;
			}
		}

		internal Batch BeginBatch()
		{
			lock (_syncSave)
				_batches++;
			return new Batch(this);
		}

		internal readonly struct Batch : IDisposable
		{
			private readonly FileStorageLog _log;
			internal Batch(FileStorageLog log) => _log = log;

			public void Dispose()
			{
				lock (_log._syncSave)
				{
					if (--_log._batches == 0 && _log._suspended)
						_log.Unload();
				}
			}
		}

		private static readonly Regex LogName = new Regex(@"(?<y>[0-9]{4})(?<m>[0-9]{2})\.log");

		/// <summary>
		/// Файлы журнала (Log/yyyyMM/yyyyMM.log) с месяцем, к которому они относятся, по возрастанию месяца
		/// </summary>
		private List<KeyValuePair<DateTime, string>> GetLogFiles()
		{
			var result = new List<KeyValuePair<DateTime, string>>();
			var rootLogDir = GetRootLogDir();
			if (!Directory.Exists(rootLogDir))
				return result;

			foreach (var file in Directory.EnumerateFiles(rootLogDir, "*.log", new EnumerationOptions
			{ RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
			{
				var match = LogName.Match(Path.GetFileName(file));
				if (!match.Success)
					continue;
				var year = int.Parse(match.Groups["y"].Value);
				var month = int.Parse(match.Groups["m"].Value);
				if (year < 1 || month < 1 || month > 12) continue;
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
			System.Threading.Tasks.Task completion;
			lock (_syncSave)
			{
				_suspended = true;
				if (_batches == 0)
					Unload(closing: true);
				completion = _snapshotTask;
			}
			if (!System.Threading.Monitor.IsEntered(_syncSave)) completion.GetAwaiter().GetResult();
		}

		public void Write(EventType type, string fileId, long size, string folderId)
		{
			var started = PublicationMetrics.Start(PublicationMetrics.Journal);
			var dateTime = DateTime.UtcNow;
			Write(new EventMessage()
			{
				Time = dateTime,
				Id = fileId,
				FolderId = folderId,
				Type = type,
				Size = size
			});
			PublicationMetrics.Record(PublicationMetrics.Journal, started);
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
				_generation++;

				_scope = null;
				_files = null;

				if (eventMessages.Count > 0)
					Save(eventMessages, DateTime.UtcNow);
				if (notSaved.Count > 0)
					Save(notSaved, DateTime.UtcNow);
			}
		}
		public void Write(EventMessage eventMessage)
		{
			lock (_syncSave)
			{
				_newEvents.Add(eventMessage);
				_scope?.Add(eventMessage);
				if ((_suspended && _batches == 0) || _newEvents.Count >= FlushThreshold)
					FlushOrRetry();
			}
		}

		public void Flush()
		{
			long started = 0, finished = 0;
			lock (_syncSave)
			{
				if (_newEvents.Any())
				{
					started = PublicationMetrics.Start(PublicationMetrics.Flush);
					Save(_newEvents, DateTime.UtcNow, trackAppend: true);
					if (started != 0) finished = System.Diagnostics.Stopwatch.GetTimestamp();
					_scope?.Commit(_newEvents);
					_newEvents.Clear();
					if (_newEvents.Capacity > 8192)
						_newEvents.TrimExcess();
				}
			}
			// A listener may append another event. Never notify it before clearing the committed batch.
			PublicationMetrics.Record(PublicationMetrics.Flush, started, finished);
		}

		private void Check()
		{
			lock (_syncSave)
			{
				if (_scope == null)
					return;
				foreach (var file in _files)
				{
					var info = new FileInfo(file.FileName);
					if (!info.Exists) { Reload(); return; }
					if (info.Length == file.Position && info.LastWriteTimeUtc == file.LastWriteTimeUtc)
						continue;

					if (info.Length <= file.Position || file != _files[_files.Count - 1] || !_snapshotTask.IsCompleted)
					{
						// После усечения или замены прежние записи могут исчезнуть.
						// Собираем новый индекс отдельно и сохраняем несброшенные события.
						Reload();
						return;
					}

					long previous = file.Position;
					LoadFromFile(file, _scope);
					_tailBytes += file.Position - previous;
					file.LastWriteTimeUtc = info.LastWriteTimeUtc;
				}
			}
		}

		private void Reload()
		{
			_generation++;
			var logs = GetLogFiles();
			var files = new List<FileInfoLocal>();
			var scope = new EventMessageScope { Loading = true };
			_snapshotNeeded = !ReadSnapshot(scope, logs, files);
			_tailBytes = 0;
			if (_snapshotNeeded)
			{
				if (files.Count > 0) scope = scope.RestartLoading();
				files.Clear();
			}
			int restored = files.Count;
			for (int i = 0; i < logs.Count; i++)
			{
				var log = logs[i];
				FileInfoLocal file;
				if (i < restored)
				{
					file = files[i];
					if (i < restored - 1 || new FileInfo(file.FileName).Length == file.Position) continue;
				}
				else
				{
					file = new FileInfoLocal { FileName = log.Value, LastWriteTimeUtc = File.GetLastWriteTimeUtc(log.Value) };
					files.Add(file);
				}
				scope.SetMinMax(log.Key);
				long start = file.Position;
				LoadFromFile(file, scope);
				_tailBytes += file.Position - start;
			}
			scope.FinishLoading();
			foreach (var pending in _newEvents)
				scope.Add(pending);
			_files = files;
			_scope = scope;
		}

		private static FileStream OpenJournal(string path)
		{
			// Retry only the open, never a partial append. The monthly directory usually exists.
			FileStream Open() => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
			try { return Open(); }
			catch (DirectoryNotFoundException)
			{
				Directory.CreateDirectory(Path.GetDirectoryName(path));
				return Open();
			}
		}

		private void Save(List<EventMessage> items, DateTime date, bool trackAppend = false)
		{
			var fileName = GetFileName(date);
			long start, end, before;
			using (var stream = OpenJournal(fileName))
			{
				start = stream.Position;
				before = trackAppend && start != 0 ? BeforeAppend(fileName) : 0;
				using (var writer = new StreamWriter(stream, Encoding.UTF8, 4096, leaveOpen: true))
				{
					foreach (var item in items)
						WriteLine(writer, item);
				}
				end = stream.Position;
			}

			if (before != 0) TrackAppend(fileName, start, before, end);
			if (!trackAppend || _scope == null)
				return;

			// Write уже добавил события в индекс. Не пропускаем чужие дописывания между проверками.
			var file = _files.FirstOrDefault(x => x.FileName == fileName);
			if (file == null)
			{
				file = new FileInfoLocal { FileName = fileName };
				_files.Add(file);
			}
			if (file.Position == start)
			{
				_tailBytes += end - start;
				file.Position = end;
				file.LastWriteTimeUtc = File.GetLastWriteTimeUtc(fileName);
			}
		}

		private void LoadFromFile(DateTime time)
		{
			// Журналы помесячные: загружаем все файлы начиная с месяца time включительно.
			// Раньше перебор шёл по дням начиная с time + 1 день: журнал месяца time мог пропуститься,
			// а для DateTime.MinValue выходило около 740 тыс. итераций.
			var fromMonth = new DateTime(time.Year, time.Month, 1, 0, 0, 0, DateTimeKind.Utc);
			foreach (var logFile in GetLogFiles())
			{
				if (logFile.Key >= fromMonth)
				{
					AddFile(logFile.Value, logFile.Key);
				}
			}
			_scope.SetMinMax(time);
		}

		private void AddFile(string fileName, DateTime dateTime)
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
				LoadFromFile(fileInfoLocal, _scope);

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
		private static bool LoadFromFile(FileInfoLocal fileInfoLocal, EventMessageScope scope, DateTime? cutoff = null)
		{
			using (var fileStream = new FileStream(fileInfoLocal.FileName, FileMode.Open, FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
			{
				long position = fileStream.Length < fileInfoLocal.Position ? 0 : fileInfoLocal.Position;
				fileStream.Position = position;
				if (scope?.Loading == true)
					scope.EstimatedRows = (int)Math.Min(2 * 1024 * 1024, (fileStream.Length - position) / 76);
				var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
				Span<char> scratch = stackalloc char[256];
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
							if (cutoff.HasValue)
							{
								var line = buffer.AsSpan(start, end - start);
								if (position + start == 0 && line.StartsWith(Utf8Preamble))
									line = line.Slice(Utf8Preamble.Length);
								if (!TryTimestamp(line, out var time) || time <= cutoff.Value) return false;
							}
							else
								ParseLine(buffer, start, end - start, position + start == 0, scope, scratch);
							start = end + 1;
						}

						position += start;
						count -= start;
						if (count > 0 && start > 0)
							Buffer.BlockCopy(buffer, start, buffer, 0, count);
						// строка длиннее буфера
						if (count == buffer.Length)
						{
							if (cutoff.HasValue) return false;
							var larger = ArrayPool<byte>.Shared.Rent(checked(buffer.Length * 2));
							Buffer.BlockCopy(buffer, 0, larger, 0, count);
							ArrayPool<byte>.Shared.Return(buffer);
							buffer = larger;
						}
					}
					fileInfoLocal.Position = position;
					return count == 0;
				}
				finally
				{
					ArrayPool<byte>.Shared.Return(buffer);
				}
			}
		}

		private static bool TryTimestamp(ReadOnlySpan<byte> line, out DateTime utc)
		{
			utc = default;
			return line.Length > 28 && line[27] == 'Z' && line[28] == ';' &&
				Utf8Parser.TryParse(line.Slice(0, 28), out utc, out int used, 'O') &&
				used == 28 && utc.Kind == DateTimeKind.Utc;
		}

		private static void ParseLine(byte[] buffer, int offset, int length, bool isFileStart, EventMessageScope scope, Span<char> scratch)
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

			char[] rented = null;
			Span<char> chars = length <= scratch.Length ? scratch : (rented = ArrayPool<char>.Shared.Rent(length));
			try
			{
				var bytes = buffer.AsSpan(offset, length);
				bool canonical = TryTimestamp(bytes, out var utc);
				// Самая частая запись: SHA-1, пустая папка, однозначный тип, размер.
				// Остальные варианты проходят через общий совместимый разбор.
				if (canonical && bytes.Length >= 74 && bytes[69] == ';' && bytes[70] == ';' &&
					(uint)(bytes[71] - '0') <= 9 && bytes[72] == ';' &&
					Utf8Parser.TryParse(bytes.Slice(73), out long size, out int used) && used == bytes.Length - 73 &&
					Encoding.UTF8.GetChars(bytes.Slice(29, 40), chars) == 40 &&
					CompactKey.TryParseId(chars.Slice(0, 40), out var key))
				{
					scope.AddRow(chars.Slice(0, 40), key, utc, size, (EventType)(bytes[71] - '0'), string.Empty);
					return;
				}
				int written = Encoding.UTF8.GetChars(canonical ? bytes.Slice(29) : bytes, chars);
				var line = chars.Slice(0, written);
				if (canonical)
					ParseFields(line, utc, scope);
				else
					Parse(line, scope);
			}
			finally
			{
				if (rented != null)
					ArrayPool<char>.Shared.Return(rented);
			}
		}

		private static void Parse(ReadOnlySpan<char> line, EventMessageScope scope)
		{
			// Старые записи содержат 3–4 поля, новые — 5, включая FolderId.
			int first = line.IndexOf(';');
			if (first < 0)
				return;
			var stamp = line.Slice(0, first);
			if (!DateTime.TryParseExact(stamp, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
				|| time.Kind != DateTimeKind.Utc)
			{
				if (!DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out time)
					|| time.Kind != DateTimeKind.Utc)
				{
					if (!DateTime.TryParse(stamp, out time))
						return;
					time = DateTime.SpecifyKind(time, DateTimeKind.Utc);
				}
			}

			ParseFields(line.Slice(first + 1), time, scope);
		}

		private static void ParseFields(ReadOnlySpan<char> line, DateTime time, EventMessageScope scope)
		{
			int second = line.IndexOf(';');
			if (second < 0)
				return;
			var id = line.Slice(0, second);
			line = line.Slice(second + 1);
			int separator = line.IndexOf(';');
			string folder = null;
			if (separator >= 0 && line.Slice(separator + 1).Contains(';'))
			{
				folder = Unescape(line.Slice(0, separator).ToString());
				line = line.Slice(separator + 1);
				separator = line.IndexOf(';');
			}

			var typeField = separator < 0 ? line : line.Slice(0, separator);
			if (!int.TryParse(typeField, NumberStyles.Integer, CultureInfo.InvariantCulture, out int type))
				return;
			long size = 0;
			if (separator >= 0)
			{
				var sizeField = line.Slice(separator + 1);
				int end = sizeField.IndexOf(';');
				long.TryParse(end < 0 ? sizeField : sizeField.Slice(0, end), NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
			}
			if (CompactKey.TryParseId(id, out var key))
			{
				scope.AddRow(id, key, time, size, (EventType)type, folder);
				return;
			}
			scope.Add(new EventMessage
			{
				Time = time, Id = Unescape(id.ToString()), FolderId = folder, Type = (EventType)type, Size = size
			}, persisted: true);
		}

		internal static void WriteLine(StreamWriter writer, EventMessage item) =>
			WriteRow(writer, Escape(item.Id), item.FolderId, item.Time, item.Type, item.Size);

		internal static void WriteRow(StreamWriter writer, ReadOnlySpan<char> escapedId, string folder,
			DateTime time, EventType type, long size)
		{
			Span<char> buffer = stackalloc char[40];
			time.TryFormat(buffer, out int n, "O", CultureInfo.InvariantCulture);
			writer.Write(buffer.Slice(0, n));
			writer.Write(';');
			writer.Write(escapedId);
			writer.Write(';');
			writer.Write(Escape(folder));
			writer.Write(';');
			((int)type).TryFormat(buffer, out n, default, CultureInfo.InvariantCulture);
			writer.Write(buffer.Slice(0, n));
			writer.Write(';');
			size.TryFormat(buffer, out n, default, CultureInfo.InvariantCulture);
			writer.WriteLine(buffer.Slice(0, n));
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
				if (_batches != 0)
					return;
				if (_suspended)
				{
					try { Unload(); }
					catch (Exception ex) { LogError(ex); }
					return;
				}
				try { Flush(); }
				catch (Exception ex) { LogError(ex); }
				SaveRange();
				if (_scope == null)
					return;
				if (Environment.TickCount64 - _lastQuery >= IndexIdleMilliseconds)
				{
					SaveSnapshot();
					_scope = null;
					_files = null;
					return;
				}
				try { Check(); SaveSnapshot(); }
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

		public List<EventMessage> GetChangedIds(DateTime time, int take) =>
			take <= 0 ? new List<EventMessage>() : Index(time).GetByDate(time, take);

		public List<EventMessage> GetChangesToIds(DateTime time) => Index(time).GetToDate(time);

		public List<EventMessage> GetAll() => Index(DateTime.UtcNow).GetAll();

		public void Clear()
		{
			lock (_syncSave)
			{
				_newEvents.Clear();
				_generation++;
				_files = null;
				_scope = null;
			}
		}

		public bool IsExists(string id) => Index().LatestEntry(id).HasValue;

		public DateTime? GetDateById(string id) => Index().LatestEntry(id)?.Time;

		internal DateTime? FolderDate(string id, string folder) => Index().LatestEntry(id, folder)?.Time;
		internal HashSet<string> KnownFolders(string id) => Index().KnownFolders(id);

		public void Refresh(DateTime time) => Index(time);

		public EventMessage GetLast() => Index().GetLast();

		// Запись и обычное чтение файлов не требуют индекса истории. Снимок остаётся
		// доступным текущему запросу, даже если фабрика тем временем вытеснит хранилище.
		private EventMessageScope Index(DateTime? time = null)
		{
			lock (_syncSave)
			{
				if (_scope == null)
					Reload();
				else if (time.HasValue && time.Value <= DateTime.UtcNow &&
					(_scope._minTime > time.Value || time.Value > _scope._maxTime))
					LoadFromFile(time.Value);

				_lastQuery = Environment.TickCount64;
				var result = _scope;
				if (_suspended && _batches == 0)
				{
					_scope = null;
					_files = null;
				}
				return result;
			}
		}
	}
}
