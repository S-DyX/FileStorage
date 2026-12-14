using FileStorage.Core.Entities;
using FileStorage.Core.Helpers;
using System;
using System.IO;
using System.Linq;

namespace FileStorage.Core.Interfaces
{
	public partial class FileStorageLog
	{
		internal void Restore(IFileStorageVirtual files, Func<string, string, string> resolveFolder = null)
		{
			lock (_cleanup)
			{
				using var batch = BeginBatch();
				EventMessageScope history;
				lock (_syncSave)
				{
					var logs = GetLogFiles();
					if (_scope != null && (_files.Count != logs.Count ||
						_files.Any(file => !File.Exists(file.FileName))))
						Reload();
					else
						Check();
					// При пустом журнале достаточно очереди записи, без индекса всех событий.
					history = _scope ?? (logs.Count != 0 || _newEvents.Count != 0 ? Index() : null);
				}

				FileStorageVirtual.Refresh(files, _rootDirectory, entry =>
				{
					var id = FileArchive.GetStoredName(Path.GetFileName(entry.Path));
					var folder = resolveFolder?.Invoke(entry.Path, id);
					if (resolveFolder != null && folder == null) return;
					var previous = history?.LatestEntry(id, folder);
					var size = entry.Length;
					if (entry.Path.EndsWith(FileArchive.Extension, StringComparison.OrdinalIgnoreCase))
					{
						if (previous is { Type: EventType.FileSave } saved &&
							saved.Time >= entry.Created && saved.Time >= entry.Modified) return;
						var length = FileArchive.GetLength(entry.Path);
						if (length >= 0) size = length;
					}
					if (previous is { Type: EventType.FileSave } last &&
						last.Time >= entry.Created && last.Size == size) return;

					var time = entry.Created;
					if (previous.HasValue && time <= previous.Value.Time)
						time = entry.Modified > previous.Value.Time ? entry.Modified : DateTime.UtcNow;
					Write(new EventMessage
					{
						Type = EventType.FileSave, Id = id, FolderId = folder, Time = time, Size = size
					});
				});
				Flush();
			}
		}
	}
}
