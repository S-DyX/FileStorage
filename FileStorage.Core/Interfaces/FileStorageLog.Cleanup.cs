using FileStorage.Core.Entities;
using FileStorage.Core.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FileStorage.Core.Interfaces
{
	public partial class FileStorageLog
	{
		private readonly object _cleanup = new object();

		internal void ClearExpired(DateTime cutoff, bool folders, Action<EventMessage> delete,
			Action<DateTime, Func<string, bool>> scan, int parallelism) =>
			ClearExpiredItems(cutoff, folders, delete, (date, fresh) => scan(date, id => fresh(id, null)), parallelism);

		internal void ClearExpiredItems(DateTime cutoff, bool folders, Action<EventMessage> delete,
			Action<DateTime, Func<string, string, bool>> scan, int parallelism, bool localFiles = false)
		{
			lock (_cleanup)
			{
				using var batch = BeginBatch();
				bool HasFreshSave(string id, string folder)
				{
					lock (_syncSave) return Index().HasFreshSave(id, cutoff, folder);
				}
				// Без загруженного индекса сначала проверяем только UTC-метки.
				// Старый формат, неполная строка или истёкшая запись требуют обычного разбора.
				List<KeyValuePair<DateTime, string>> logs;
				lock (_syncSave)
				{
					Flush();
					logs = _scope == null ? GetLogFiles() : null;
				}
				if (logs != null && logs.All(log => LoadFromFile(new FileInfoLocal { FileName = log.Value }, null, cutoff)))
				{
					scan(cutoff, HasFreshSave);
					return;
				}

				EventMessageScope snapshot;
				Dictionary<string, long> positions = null;
				lock (_syncSave)
				{
					Flush();
					Index(DateTime.MinValue);
					Check();
					snapshot = _scope;
					// Если все события свежие, сохраняем прогретый индекс для следующих запросов.
					if (snapshot.EarliestEvent <= cutoff)
					{
						positions = _files.ToDictionary(file => file.FileName, file => file.Position);
						_generation++;
						_scope = null;
						_files = null;
					}
				}
				if (positions == null)
				{
					scan(cutoff, HasFreshSave);
					return;
				}

				// Отсоединённый индекс остаётся неизменным, дописанный хвост переносим при замене.
				var expired = snapshot.CleanupRows(cutoff, fresh: false);
				if (expired.Any())
				{
					var deletions = snapshot.CleanupRows(cutoff, fresh: false, candidatesOnly: true);
					// Для небольших журналов дешевле сразу проверить отдельные пути.
					if (localFiles && snapshot.ManyExpired(cutoff))
					{
						var filter = new TtlFileFilter(_rootDirectory);
						deletions = snapshot.CleanupRows(cutoff, fresh: false, filter, candidatesOnly: true);
					}
					var candidates = deletions.Where(item => snapshot.CanExpire(item, cutoff, folders));
					if (parallelism == 1)
					{
						foreach (var item in candidates)
							delete(item);
					}
					else
						Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, delete);

					ReplaceHistory(snapshot, cutoff, positions);
				}
				scan(cutoff, (id, folder) => snapshot.HasFreshSave(id, cutoff, folder));
			}
		}

		private void ReplaceHistory(EventMessageScope snapshot, DateTime cutoff, Dictionary<string, long> positions)
		{
			var temporary = Path.Combine(GetRootLogDir(), Guid.NewGuid().ToString("N") + ".tmp");
			try
			{
				// Создаём замену до перемещения старых журналов. Пустая выборка
				// не должна создавать журнал, содержащий только BOM.
				// Один дескриптор для снимка и хвоста. Повторное открытие временного
				// файла на Windows может завершиться ошибкой совместного доступа.
				using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
				using (var writer = new StreamWriter(output, Encoding.UTF8, 4096, leaveOpen: true))
					snapshot.WriteFresh(writer, cutoff);

				lock (_syncSave)
				{
					Flush();
					var files = GetLogFiles().Select(pair => pair.Value).ToList();
					if (positions.Keys.Except(files).Any())
						throw new IOException("Journal removed during TTL cleanup");

					foreach (var file in files)
					{
						positions.TryGetValue(file, out long offset);
						using var source = File.OpenRead(file);
						if (source.Length < offset)
							throw new IOException("Journal truncated during TTL cleanup");
						if (source.Length == offset)
							continue;
						// Новый месяц мог начаться во время очистки.
						if (offset == 0 && source.ReadByte() == 0xEF && source.ReadByte() == 0xBB && source.ReadByte() == 0xBF)
							offset = 3;
						source.Position = offset;
						source.CopyTo(output);
					}
					var length = output.Position;
					output.Dispose();

					var target = GetFileName(DateTime.UtcNow);
					Directory.CreateDirectory(Path.GetDirectoryName(target));
					var archived = new List<(string Original, string Backup)>();
					try
					{
						foreach (var file in files)
						{
							var backup = $"{file}_{Guid.NewGuid()}.old";
							File.Move(file, backup);
							archived.Add((file, backup));
						}
						if (length > Utf8Preamble.Length)
							File.Move(temporary, target);
					}
					catch
					{
						foreach (var file in archived)
							File.Move(file.Backup, file.Original);
						throw;
					}
					_generation++;
					_scope = null;
					_files = null;
				}
			}
			finally
			{
				File.Delete(temporary);
			}
		}
	}
}
