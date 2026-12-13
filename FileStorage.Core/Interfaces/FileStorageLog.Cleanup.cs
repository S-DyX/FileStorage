using FileStorage.Core.Entities;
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
			Action<DateTime, Func<string, bool>> scan, int parallelism)
		{
			lock (_cleanup)
			{
				using var batch = BeginBatch();
				EventMessageScope snapshot;
				Dictionary<string, long> positions;
				lock (_syncSave)
				{
					Flush();
					Index(DateTime.MinValue);
					Check();
					// Отсоединяем компактный индекс. Новые записи можно сбрасывать
					// обычными порциями, дописанный хвост перенесём при замене.
					snapshot = _scope;
					positions = _files.ToDictionary(file => file.FileName, file => file.Position);
					_scope = null;
					_files = null;
				}

				var expired = snapshot.CleanupRows(cutoff, fresh: false);
				if (!folders || expired.Any())
				{
					var candidates = expired.Where(item => snapshot.CanExpire(item, cutoff, folders));
					if (parallelism == 1)
					{
						foreach (var item in candidates)
							delete(item);
					}
					else
						Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, delete);

					ReplaceHistory(snapshot.CleanupRows(cutoff, fresh: true), positions);
				}
				scan(cutoff, id => snapshot.HasFreshSave(id, cutoff));
			}
		}

		private void ReplaceHistory(IEnumerable<EventMessage> retained, Dictionary<string, long> positions)
		{
			var temporary = Path.Combine(GetRootLogDir(), Guid.NewGuid().ToString("N") + ".tmp");
			try
			{
				// Создаём замену до перемещения старых журналов. Пустая выборка
				// не должна создавать журнал, содержащий только BOM.
				using (var writer = new StreamWriter(temporary, false, Encoding.UTF8, 4096))
					foreach (var item in retained)
						WriteLine(writer, item);

				lock (_syncSave)
				{
					Flush();
					var files = GetLogFiles().Select(pair => pair.Value).ToList();
					if (positions.Keys.Except(files).Any())
						throw new IOException("Journal removed during TTL cleanup");

					long length;
					using (var output = new FileStream(temporary, FileMode.Append, FileAccess.Write, FileShare.None))
					{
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
						length = output.Position;
					}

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
