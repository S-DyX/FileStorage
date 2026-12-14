using FileStorage.Core.Contracts;
using FileStorage.Core.Entities;
using FileStorage.Core.Helpers;
using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;


namespace FileStorage.Core
{
	/// <summary>
	/// Hierarchical file storage stored on disk
	/// </summary>
	public sealed partial class FolderStorage : IFolderStorage, IDisposable
	{
		private readonly string _name;
		private readonly IFileStorageSettings _settings;
		private readonly IFileStorageVirtual _fileStorageVirtual;
		private readonly ILocalLogger _localLogger;
		private readonly FileStorageLog _log;
		internal FileStorageLog Log => _log;
		private readonly string _rootDirectory;
		// Глубина дерева каталогов этого хранилища. Хранится отдельно от общих настроек,
		// чтобы ChangeDepthDirectory не влиял на другие хранилища с теми же настройками.
		private int _depth;
		private static readonly StringComparison PathComparison =
			OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		/// <summary>
		/// Ctor
		/// </summary>
		/// <param name="name">Name of root directory</param>
		public FolderStorage(string name)
			: this(name, new FileStorageSettings(), new FileStorageVirtual(), null)
		{ }

		public FolderStorage(string name, IFileStorageSettings settings, IFileStorageVirtual fileStorageVirtual, ILocalLogger localLogger)
		{
			_name = name;
			_settings = settings;
			_fileStorageVirtual = fileStorageVirtual;
			_localLogger = localLogger;
			_rootDirectory = GetRoot(_settings, name);
			_depth = LoadDepth();
			_log = new FileStorageLog(_rootDirectory, _localLogger);
		}

		public static string GetRoot(IFileStorageSettings settings, string name)
		{
			return Path.Combine(settings.RootDirectory, name) + Path.DirectorySeparatorChar;
		}

		/// <summary>
		///  <see cref="IFileStorage{TValue}.Save(FileContainer)"/>
		/// </summary>
		/// <param name="file"></param>
		/// <returns></returns>
		public string Save(FileContainer file)
		{
			var info = new FolderStorageInfo() { FileId = file.Id, FolderId = file.Id };
			Save(file.Stream, info);
			return file.Id;
		}

		private long SaveToPath(Stream input, FolderStorageInfo info) =>
			FilePublication.SaveStream(_fileStorageVirtual, _log, _settings.Compression, _localLogger, input,
				GetFullFileName(info, true), info.FolderId);

		private void MoveFile(string fileNameTo, string filenameFrom, FileInfo fileInfo, FolderStorageInfo info, bool contentAddressed = false, FileStream writer = null)
		{
			using var guard = PathLocks.Logical.Enter(fileNameTo);
			FilePublication.PublishAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
				fileNameTo, filenameFrom, fileInfo.Name, info.FolderId, contentAddressed, null, default, writer).GetAwaiter().GetResult();
		}

		private void DeleteArchive(string fileName)
		{
			var archive = FileArchive.GetArchiveName(fileName);
			if (_fileStorageVirtual.Exists(archive))
				_fileStorageVirtual.Delete(archive);
		}

		/// <summary>
		/// Дописывать можно только в несжатый файл: архив распаковывается на место файла.
		/// </summary>
		private void ExtractArchive(string fileName)
		{
			var archive = FileArchive.GetArchiveName(fileName);
			if (_fileStorageVirtual.Exists(fileName) || !_fileStorageVirtual.Exists(archive))
				return;

			var tempFileName = GetTempFileName(fileName, "extract");
			try
			{
				FileArchive.Extract(archive, tempFileName);
				_fileStorageVirtual.Move(tempFileName, fileName);
			}
			finally
			{
				FileArchive.TryDelete(tempFileName);
			}
			_fileStorageVirtual.Delete(archive);
		}

		/// <summary>
		/// <see cref="IFolderStorage.SaveToFile(SaveFileRequest)"/>
		/// </summary>
		/// <param name="request"></param> 
		public void SaveToFile(SaveFileRequest request)
		{
			var info = new FolderStorageInfo()
			{
				FileId = request.Id,
				FolderId = request.FolderId
			};
			var fileName = GetFullFileName(info, true);
			var fileInfo = new FileInfo(fileName);
			var tempFileName = GetTempFileName(fileName, request.SessionId);
			TcpUploads.Append(tempFileName, request, _fileStorageVirtual,
				() => MoveFile(fileName, tempFileName, fileInfo, info));
		}

		/// <summary>
		/// <see cref="IFileStorage{TValue}.ClearTtl(DateTime)"/>
		/// </summary>
		/// <param name="date"></param>
		public void ClearTtl(DateTime date)
		{
			_localLogger?.Info($"TTL Start:{date}");
			_log.ClearExpiredItems(date, folders: true, item =>
			{
				Delete(new FolderStorageInfo { FileId = item.Id, FolderId = item.FolderId, StorageName = _name });
				_localLogger?.Info("TTL:" + item.Id);
			}, DeleteExpiredFiles, MaxIoParallelism);
		}

		public void Drop()
		{
			ResetStorage();
		}

		private static string GetTempFileName(string fileName, string sessionId = "")
		{
			return $"{fileName}_{sessionId ?? string.Empty}.tmp";
		}

		public Stream GetWriteStream(FolderStorageInfo info)
		{
			throw new NotImplementedException();
		}

		/// <summary>
		/// <see cref="IFolderStorage.Append(byte[], FolderStorageInfo)"/>
		/// </summary>
		/// <param name="array"></param>
		/// <param name="id"></param>
		public void Append(byte[] array, FolderStorageInfo info)
		{
			var fullName = GetFullFileName(info, true);
			using var guard = PathLocks.Logical.Enter(fullName);
			ExtractArchive(fullName);

			long length;
			using (var stream = FilePublication.OpenOutput(fullName, append: true, asyncIO: false))
			{
				stream.Write(array, 0, array.Length);
				// Сброс в ОС без fsync — как и при обычном сохранении файла. Раньше Flush(true)
				// на каждый вызов заставлял ждать физической записи на диск.
				stream.Flush();
				// размер берём из потока, а не отдельным запросом к файловой системе
				length = stream.Length;
			}
			if (!_fileStorageVirtual.Exists(fullName))
			{
				_fileStorageVirtual.Add(fullName);
			}
			// раньше дописанный файл не попадал в журнал и не был виден синхронизации
			_log.Write(EventType.FileSave, info.FileId, length, info.FolderId);
		}


		/// <summary>
		/// <see cref="IFolderStorage.Save(byte[], FolderStorageInfo)"/>
		/// </summary>
		/// <param name="array"></param>
		/// <param name="id"></param>
		public void Save(byte[] array, FolderStorageInfo info)
		{
			// поток поверх массива, без копирования данных
			using (var stream = new MemoryStream(array, 0, array?.Length ?? 0, writable: false, publiclyVisible: true))
			{
				Save(stream, info);
			}
		}

		/// <summary>
		/// <see cref="IFolderStorage.Get(string)"/>
		/// </summary>
		/// <param name="id"></param>
		/// <returns></returns>
		public FileContainer Get(FolderStorageInfo info)
		{
			return new FileContainer
			{
				Id = info.FileId,
				Stream = GetStream(info)
			};
		}

		/// <summary>
		/// <see cref="IFolderStorage.GetStream(FolderStorageInfo)"/>
		/// </summary>
		/// <param name="info"></param>
		/// <returns></returns>
		public Stream GetStream(FolderStorageInfo info)
		{
			return GetStream(info, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete | FileShare.Read | FileShare.Write);
		}

		public Stream GetStream(FolderStorageInfo info, FileMode mode, FileAccess access, FileShare share)
		{
			var fileName = Path.Join(ResolveDirectory(info, access != FileAccess.Read || mode != FileMode.Open), info.FileId);
			if (_fileStorageVirtual.Exists(fileName))
			{
				return new FileStream(fileName, mode, access,
					share);
			}

			var archive = FileArchive.GetArchiveName(fileName);
			if (!_fileStorageVirtual.Exists(archive))
				return null;
			if (mode != FileMode.Open || access != FileAccess.Read)
				throw new NotSupportedException($"File {info.FileId} is stored as an archive and can be opened only for reading");
			// архив распаковывается прозрачно: поток с исходным содержимым, с перемоткой
			return FileArchive.OpenRead(archive);
		}

		/// <summary>
		/// <see cref="IFolderStorage.Delete(string)"/>
		/// </summary>
		/// <param name="info"></param>
		/// <returns></returns>
		public bool Delete(FolderStorageInfo info)
		{
			var directory = ResolveDirectory(info, true);
			if (string.IsNullOrWhiteSpace(info.FileId))
			{
				if (IsRootDirectory(directory))
					return false;
				_fileStorageVirtual.DeleteDirectory(directory);
				return true;
			}

			var fileName = Path.Join(directory, info.FileId);
			using var guard = PathLocks.Logical.Enter(fileName);
			var archive = FileArchive.GetArchiveName(fileName);
			var exists = _fileStorageVirtual.Exists(fileName);
			var archived = _fileStorageVirtual.Exists(archive);
			if (!exists && !archived)
				return false;

			if (exists)
				_fileStorageVirtual.Delete(fileName);
			if (archived)
				_fileStorageVirtual.Delete(archive);
			if (!IsRootDirectory(directory))
				FileStorageVirtual.TryRemoveEmptyDirectory(directory);

			if (!info.DoNotNeedLog)
			{
				_log.Write(new EventMessage()
				{
					Type = EventType.FileDelete,
					Id = info.FileId,
					// папка нужна, чтобы удаление не затронуло файл с тем же id в других папках
					FolderId = info.FolderId,
					Time = DateTime.UtcNow
				});
			}

			return true;
		}
		/// <summary>
		/// <see cref="IFolderStorage.DeleteTemp(FolderStorageInfo)"/>
		/// </summary>
		/// <param name="info"></param>
		/// <returns></returns>
		public bool DeleteTemp(FolderStorageInfo info)
		{
			var fileName = GetFullFileName(info);
			var directory = Path.GetDirectoryName(fileName);
			if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
				return false;

			// Временные файлы пишутся как "<файл>_<sessionId>.tmp" (см. SaveToFile).
			// sessionId сюда не передаётся, поэтому удаляем временные файлы всех сессий этого файла.
			var tempFiles = Directory.GetFiles(directory, Path.GetFileName(fileName) + "_*.tmp", SearchOption.TopDirectoryOnly);
			foreach (var tempFile in tempFiles)
			{
				TcpUploads.DeleteTemp(tempFile, _fileStorageVirtual);
			}
			return tempFiles.Length > 0;
		}

		/// <summary>
		/// <see cref="IFolderStorage.Exists(FolderStorageInfo)"/>
		/// </summary>
		/// <param name="info"></param>
		/// <returns></returns>
		public bool Exists(FolderStorageInfo info)
		{
			if (_fileStorageVirtual is FileStorageVirtual local)
			{
				int depth = _depth;
				var path = BuildPath(info, depth);
				if (path.Indexed(local) || local.ProbeStored(path.FullName())) return true;
				if (!NeedsFullId(info.FolderId, depth) || string.IsNullOrWhiteSpace(info.FileId)) return false;
				var legacy = FindLegacyDirectory(info, false);
				if (legacy == null) return false;
				var oldPath = Path.Join(legacy, info.FileId);
				return local.Exists(oldPath) || local.Exists(FileArchive.GetArchiveName(oldPath));
			}
			var fileName = GetFullFileName(info);
			return _fileStorageVirtual.Exists(fileName) || _fileStorageVirtual.Exists(FileArchive.GetArchiveName(fileName));
		}

		private const string FolderDirectory = StoragePath.FolderDirectory;

		private static bool NeedsFullId(string id, int depth) => depth <= 1 || id.Length <= depth;

		private StoragePath BuildPath(FolderStorageInfo info, int depth)
		{
			var id = info.FolderId ?? throw new ArgumentNullException("FolderId");
			if (info.FileId == null) throw new ArgumentNullException("FileId");
			return new StoragePath(_rootDirectory, id, info.FileId, depth, id.Length, NeedsFullId(id, depth));
		}

		private string GetDirectory(FolderStorageInfo info, int depth) => BuildPath(info, depth).DirectoryName();

		private static bool Stored(string path) => File.Exists(path) || File.Exists(FileArchive.GetArchiveName(path));

		private string ResolveDirectory(FolderStorageInfo info, bool modifying)
		{
			var directory = GetDirectory(info, _depth);
			if (!NeedsFullId(info.FolderId, _depth) || string.IsNullOrWhiteSpace(info.FileId)
				|| Stored(Path.Join(directory, info.FileId))) return directory;

			return FindLegacyDirectory(info, modifying) ?? directory;
		}

		private string FindLegacyDirectory(FolderStorageInfo info, bool modifying)
		{
			var legacy = LegacyDirectory(info.FolderId, _depth);
			var oldFile = Path.Join(legacy, info.FileId);
			if (IsServiceFile(oldFile) || !Stored(oldFile)) return null;

			// Несколько FolderId могли ссылаться на один старый путь. Не присваиваем
			// файл первой обратившейся папке и не меняем его без известного владельца.
			var owners = LegacyOwners(info.FileId, legacy);
			if (owners.Count > 0 && !owners.Contains(info.FolderId)) return null;
			if (modifying && owners.Count != 1)
				throw new IOException("Cannot modify a legacy file with ambiguous FolderId: " + oldFile);
			return legacy;
		}

		private HashSet<string> LegacyOwners(string fileId, string legacy)
		{
			var owners = _log.KnownFolders(fileId);
			owners.RemoveWhere(id => id.Length == 0 || !NeedsFullId(id, _depth)
				|| !string.Equals(Path.TrimEndingDirectorySeparator(LegacyDirectory(id, _depth)), Path.TrimEndingDirectorySeparator(legacy), PathComparison)
				|| Stored(Path.Join(GetDirectory(new FolderStorageInfo { FolderId = id, FileId = fileId }, _depth), fileId)));
			return owners;
		}

		private string LegacyDirectory(string id, int depth) =>
			new StoragePath(_rootDirectory, id, string.Empty, depth,
				depth > 1 ? id.Length : _settings.ElementsCount).DirectoryName();

		/// <summary>
		/// <see cref="IFileStorage{TValue}.ChangeDepthDirectory(int, int)"/>
		/// </summary>
		/// <param name="oldDepth"></param>
		/// <param name="newDepth"></param>
		public void ChangeDepthDirectory(int oldDepth, int newDepth)
		{
			// oldDepth не используется: текущая глубина хранится в _depth.
			if (newDepth < 0)
				throw new ArgumentOutOfRangeException(nameof(newDepth));
			if (!Directory.Exists(_rootDirectory))
			{
				_depth = newDepth;
				SaveDepth(newDepth);
				return;
			}
			// При глубине 0 и 1 FolderId попадает в путь не целиком (обрезается по ElementsCount
			// или теряется первый символ), поэтому восстановить его из пути и перенести файлы нельзя.
			if (_depth <= 1)
				throw new NotSupportedException($"Changing depth is not supported when current depth is {_depth}: FolderId can not be restored from the path");

			var logDirectory = GetLogDirectory();
			// перечисляем лениво: массив всех путей хранилища целиком не строится
			var files = Directory.EnumerateFiles(_rootDirectory, "*", SearchOption.AllDirectories)
				.Where(f => !IsServiceFile(f));

			// Сначала вычисляем все новые пути: если для какого-то файла путь построить нельзя,
			// исключение возникнет до того, как будет перенесён хотя бы один файл.
			var moves = new List<KeyValuePair<string, string>>();
			foreach (var file in files)
			{
				var folderId = GetFolderIdFromPath(file);
				var fileId = Path.GetFileName(file);
				if (folderId == null)
				{
					// После уменьшения глубины старый файл в корне может стать недоступен.
					if (newDepth >= _depth) continue;
					var owners = LegacyOwners(FileArchive.GetStoredName(fileId), Path.GetDirectoryName(file));
					if (owners.Count != 1)
						throw new IOException("Cannot change depth for a legacy file with ambiguous FolderId: " + file);
					folderId = owners.Single();
				}
				var newDirectoryName = GetDirectory(new FolderStorageInfo()
				{
					FolderId = folderId,
					FileId = fileId
				}, newDepth);
				var destFileName = Path.Join(newDirectoryName, fileId);
				if (!string.Equals(file, destFileName, PathComparison))
				{
					if (File.Exists(destFileName))
						throw new IOException("Destination already exists: " + destFileName);
					moves.Add(new KeyValuePair<string, string>(file, destFileName));
				}
			}

			foreach (var move in moves)
			{
				_fileStorageVirtual.AddDirectory(Path.GetDirectoryName(move.Value), true);
				_fileStorageVirtual.Move(move.Key, move.Value);
			}

			_depth = newDepth;
			// сохраняем глубину, чтобы после перезапуска файлы искались по новой схеме
			SaveDepth(newDepth);
			DeleteEmptyDirectories(_rootDirectory, logDirectory);
		}

		private string GetLogDirectory()
		{
			return Path.Combine(_rootDirectory, "Log") + Path.DirectorySeparatorChar;
		}

		private const string DepthFileName = "depth.config";

		private string GetDepthFileName()
		{
			return Path.Combine(_rootDirectory, DepthFileName);
		}

		/// <summary>
		/// Глубина дерева этого хранилища. После ChangeDepthDirectory она сохраняется в каталоге хранилища,
		/// чтобы после перезапуска файлы искались по фактической схеме, а не по TreeDepth из настроек.
		/// </summary>
		private int LoadDepth()
		{
			var fileName = GetDepthFileName();
			try
			{
				int depth;
				if (File.Exists(fileName)
					&& int.TryParse(File.ReadAllText(fileName).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out depth)
					&& depth >= 0)
				{
					return depth;
				}
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
			{
				_localLogger?.Error($"Can not read {fileName}", e);
			}
			return _settings.Depth;
		}

		private void SaveDepth(int depth)
		{
			Directory.CreateDirectory(_rootDirectory);
			File.WriteAllText(GetDepthFileName(), depth.ToString(CultureInfo.InvariantCulture));
		}

		/// <summary>
		/// Служебные файлы в каталоге хранилища: журнал, временные файлы, файл глубины дерева
		/// </summary>
		private bool IsServiceFile(string fileName)
		{
			return fileName.StartsWith(GetLogDirectory(), PathComparison)
				|| fileName.EndsWith(".tmp", PathComparison)
				|| string.Equals(fileName, GetDepthFileName(), PathComparison);
		}

		private bool IsRootDirectory(string directory)
		{
			return string.Equals(directory.TrimEnd(Path.DirectorySeparatorChar), _rootDirectory.TrimEnd(Path.DirectorySeparatorChar), PathComparison);
		}

		/// <summary>
		/// FolderId по пути файла. При глубине больше 1 путь — это символы FolderId по уровням плюс остаток,
		/// поэтому FolderId восстанавливается склейкой каталогов. При глубине 0–1 он хранится в пути не полностью,
		/// а у файлов в корне его нет — тогда возвращается null.
		/// </summary>
		private string GetFolderIdFromPath(string fileName)
		{
			var directory = Path.GetDirectoryName(fileName);
			if (string.Equals(Path.GetDirectoryName(directory), Path.Join(_rootDirectory, FolderDirectory), PathComparison))
			{
				var encoded = Path.GetFileName(directory);
				if (!encoded.StartsWith("f", StringComparison.Ordinal)) return null;
				try { return Encoding.UTF8.GetString(Convert.FromHexString(encoded.Substring(1))); }
				catch (FormatException) { return null; }
			}
			if (_depth <= 1) return null;
			var fileDirectory = Path.GetDirectoryName(fileName) + Path.DirectorySeparatorChar;
			if (fileDirectory.Length <= _rootDirectory.Length || !fileDirectory.StartsWith(_rootDirectory, PathComparison))
				return null;
			var relativeDirectory = fileDirectory.Substring(_rootDirectory.Length, fileDirectory.Length - _rootDirectory.Length - 1);
			return relativeDirectory.Replace(Path.DirectorySeparatorChar.ToString(), string.Empty);
		}

		/// <summary>
		/// Удаляет с диска файлы старше date, о которых нет свежих записей в журнале (например, записанные
		/// до появления журнала), а также временные файлы и архивы журнала старше date.
		/// </summary>
		private void DeleteExpiredFiles(DateTime date, Func<string, string, bool> hasFreshSave)
		{
			// Файлы со свежими записями не трогаем: при повторном сохранении того же содержимого
			// файл не перезаписывается и сохраняет старую дату на диске.
			var logDirectory = GetLogDirectory();
			var depthFileName = GetDepthFileName();
			foreach (var file in Directory.EnumerateFiles(_rootDirectory, "*", SearchOption.AllDirectories))
			{
				if (string.Equals(file, depthFileName, PathComparison))
					continue;
				var fileInfo = new FileInfo(file);
				if (fileInfo.Extension == ".log")
					continue;
				var lastChange = fileInfo.CreationTimeUtc > fileInfo.LastWriteTimeUtc ? fileInfo.CreationTimeUtc : fileInfo.LastWriteTimeUtc;
				if (lastChange >= date)
					continue;
				var isStorageFile = !file.StartsWith(logDirectory, PathComparison) && !file.EndsWith(".tmp", PathComparison);
				var id = FileArchive.GetStoredName(fileInfo.Name);
				var folderId = isStorageFile ? GetFolderIdFromPath(file) : null;
				if (isStorageFile && (folderId == null || hasFreshSave(id, folderId)))
					continue;
				try
				{
					if (file.EndsWith(".tmp", PathComparison))
					{
						TcpUploads.DeleteExpired(file, date, _fileStorageVirtual);
						continue;
					}
					using var guard = PathLocks.Logical.Enter(FileArchive.GetStoredName(file));
					fileInfo.Refresh();
					if (!fileInfo.Exists || fileInfo.LastWriteTimeUtc >= date || fileInfo.CreationTimeUtc >= date) continue;
					var length = fileInfo.Length;
					_fileStorageVirtual.Delete(file);
					// Об удалении пишем в журнал, чтобы его увидела синхронизация. Без папки событие
					// относилось бы к файлу с этим id во всех папках, поэтому пишем только если папка известна.
					if (folderId != null)
					{
						_log.Write(EventType.FileDelete, id, length, folderId);
					}
				}
				catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
				{
					// файл может быть занят (например, идёт загрузка) — пропускаем его, а не прерываем очистку
					_localLogger?.Error($"TTL: can not delete {file}", e);
				}
			}
		}

		private static void DeleteEmptyDirectories(string directory, string logDirectory)
		{
			foreach (var subDirectory in Directory.GetDirectories(directory))
			{
				if ((subDirectory + Path.DirectorySeparatorChar).StartsWith(logDirectory, PathComparison))
					continue;
				DeleteEmptyDirectories(subDirectory, logDirectory);
				if (!Directory.EnumerateFileSystemEntries(subDirectory).Any())
				{
					Directory.Delete(subDirectory);
				}
			}
		}

		/// <summary>
		/// <see cref="IFileStorage{TValue}.GetCount()"/>
		/// </summary>
		/// <returns></returns>
		public long GetCount()
		{
			return FileStorageVirtual.Count(_fileStorageVirtual, _rootDirectory);
		}


		/// <summary>
		/// <see cref="IFileStorage{TValue}.GetIds(long, int)"/>
		/// </summary>
		/// <param name="offset"></param>
		/// <param name="count"></param>
		/// <returns></returns>
		public List<string> GetIds(long offset, int count) =>
			FileStorageVirtual.Ids(_fileStorageVirtual, _rootDirectory, offset, count);


		/// <summary>
		///  <see cref="IFolderStorage.RefreshLog()"/>
		/// </summary>
		public void RefreshLog()
		{
			using var batch = _log.BeginBatch();
			foreach (var file in FileStorageVirtual.DataFiles(_rootDirectory))
			{
				AddFile(new FileInfo(file));
				_fileStorageVirtual.Add(file);
			}

		}

		//public string GetLatestId()
		//{
		//	Refresh();
		//	return _fileIdsByDate.LastOrDefault().Value.LastOrDefault();
		//}

		/// <summary>
		///  <see cref="IFolderStorage.GetLog(DateTime, int)"/>
		/// </summary>
		/// <param name="time"></param>
		/// <param name="take"></param>
		/// <returns></returns>
		public List<EventMessage> GetLog(DateTime time, int take)
		{
			return _log.GetChangedIds(time, take);
		}

		/// <summary>
		/// <see cref="IFolderStorage.GetLogDateById(string)"/>
		/// </summary>
		/// <param name="id"></param>
		/// <returns></returns>
		public DateTime? GetLogDateById(FolderStorageInfo info)
		{
			return _log.FolderDate(info.FileId, info.FolderId) ?? _log.FolderDate(info.FileId, string.Empty);
		}

		private static readonly int MaxIoParallelism = Math.Max(2, Math.Min(Environment.ProcessorCount, 8));

		private void AddFile(FileInfo fileInfo)
		{
			var id = FileArchive.GetStoredName(fileInfo.Name);
			var folder = GetFolderIdFromPath(fileInfo.ToString());
			if (folder == null)
			{
				var owners = LegacyOwners(id, Path.GetDirectoryName(fileInfo.ToString()));
				if (owners.Count != 1) return;
				folder = owners.Single();
			}
			if (_log.FolderDate(id, folder) >= fileInfo.CreationTimeUtc) return;
			_log.Write(new EventMessage()
			{
				Type = EventType.FileSave,
				Id = id,
				FolderId = folder,
				Time = fileInfo.CreationTimeUtc,
				Size = GetStoredLength(fileInfo)
			});
		}

		/// <summary>
		/// Размер содержимого файла: у архива — размер распакованного файла
		/// </summary>
		private static long GetStoredLength(FileInfo fileInfo)
		{
			if (!fileInfo.Name.EndsWith(FileArchive.Extension, StringComparison.OrdinalIgnoreCase))
				return fileInfo.Length;
			var length = FileArchive.GetLength(fileInfo.FullName);
			return length >= 0 ? length : fileInfo.Length;
		}

		/// <summary>
		/// <see cref="IFolderStorage.GetFullFileName(FolderStorageInfo)"/>
		/// </summary>
		/// <param name="info"></param>
		/// <returns></returns>
		public string GetFullFileName(FolderStorageInfo info)
		{
			return GetFullFileName(info, false);
		}

		/// <summary>
		/// <see cref="IFolderStorage.Move(FolderStorageInfo, FolderStorageInfo)"/>
		/// </summary>
		/// <param name="fromId"></param>
		/// <param name="toId"></param>
		public void Move(FolderStorageInfo fromId, FolderStorageInfo toId)
		{
			var fileNameFrom = Path.Join(ResolveDirectory(fromId, true), fromId.FileId);
			var fileNameTo = Path.Join(ResolveDirectory(toId, true), toId.FileId);
			if (string.Equals(fileNameFrom, fileNameTo, PathComparison)) return;

			using var guard = PathLocks.Logical.EnterBoth(fileNameFrom, fileNameTo);
			bool plain = _fileStorageVirtual.Exists(fileNameFrom);
			if (!plain && !_fileStorageVirtual.Exists(FileArchive.GetArchiveName(fileNameFrom))) return;
			_fileStorageVirtual.AddDirectory(Path.GetDirectoryName(fileNameTo), true);
			long length;
			if (plain)
			{
				// размер берём до переноса: после него исходного файла уже нет
				length = new FileInfo(fileNameFrom).Length;
				// File.Move перезаписывает существующий файл, удалять его отдельно не нужно
				_fileStorageVirtual.Move(fileNameFrom, fileNameTo);
				DeleteArchive(fileNameTo);
			}
			else
			{
				// сжатый файл переносится архивом, без распаковки
				var archiveFrom = FileArchive.GetArchiveName(fileNameFrom);
				length = Math.Max(0, FileArchive.GetLength(archiveFrom));
				_fileStorageVirtual.Move(archiveFrom, FileArchive.GetArchiveName(fileNameTo));
				if (_fileStorageVirtual.Exists(fileNameTo))
					_fileStorageVirtual.Delete(fileNameTo);
			}

			// Журнал хранит события по паре «папка + id», поэтому удаление из старой папки
			// и сохранение в новой не перекрывают друг друга, даже если имя файла не меняется.
			_log.Write(EventType.FileMoveDelete, fromId.FileId, length, fromId.FolderId);
			_log.Write(EventType.FileSave, toId.FileId, length, toId.FolderId);
		}
		/// <summary>
		/// <see cref="IFolderStorage.GetSize(FolderStorageInfo)"/>
		/// </summary>
		/// <param name="info"></param>
		/// <returns></returns>
		public long GetSize(FolderStorageInfo info) =>
			FileStorageVirtual.Size(_fileStorageVirtual, GetFullFileName(info), _localLogger);

		/// <summary>
		/// 
		/// </summary>
		/// <param name="info"></param> 
		/// <param name="createDirectory"></param>
		/// <returns></returns>
		public string GetFullFileName(FolderStorageInfo info, bool createDirectory)
		{
			if (_fileStorageVirtual is FileStorageVirtual local)
			{
				int depth = _depth;
				var path = BuildPath(info, depth);
				if (!NeedsFullId(info.FolderId, depth))
				{
					if (createDirectory) local.AddDirectory(path.DirectoryName(), true);
					return path.FullName();
				}
				// For legacy IDs keep all ownership checks on mutations.
				if (!createDirectory)
				{
					var name = path.FullName();
					if (string.IsNullOrWhiteSpace(info.FileId) || path.Indexed(local) || Stored(name)) return name;
					var legacy = FindLegacyDirectory(info, false);
					return legacy == null ? name : Path.Join(legacy, info.FileId);
				}
			}
			var directory = ResolveDirectory(info, createDirectory);
			_fileStorageVirtual.AddDirectory(directory, createDirectory);

			return Path.Join(directory, info.FileId);
		}

		/// <summary>
		/// <see cref="IFolderStorage.Save(Stream, FolderStorageInfo)"/>
		/// </summary>
		/// <param name="stream"></param>
		/// <param name="id"></param>
		public void Save(Stream stream, FolderStorageInfo info)
		{

			SaveToPath(stream, info);
		}


		/// <summary>
		/// <see cref="IFolderStorage.SaveStream(Stream, FolderStorageInfo)"/>
		/// </summary>
		/// <param name="input"></param>
		/// <param name="info"></param>
		/// <returns></returns>
		public FileToken SaveStream(Stream input, FolderStorageInfo info)
		{
			return new FileToken(info.FileId, info.FileId, SaveToPath(input, info));
		}

		/// <summary>
		/// <see cref="IFolderStorage.DeleteAll()"/>
		/// </summary>
		public void DeleteAll()
		{
			ResetStorage();
		}

		/// <summary>
		/// Полностью очищает хранилище: убирает его файлы из кеша, останавливает журнал,
		/// удаляет каталог вместе с содержимым и создаёт пустой журнал.
		/// </summary>
		private void ResetStorage()
		{
			// кеш общий для всех хранилищ фабрики, поэтому убираем из него только файлы этого хранилища
			_fileStorageVirtual.ReleaseDirectory(_rootDirectory);
			_log.Clear();
			if (Directory.Exists(_rootDirectory))
			{
				Directory.Delete(_rootDirectory, true);
			}
			Directory.CreateDirectory(_log.GetRootLogDir());
			// файл глубины удалён вместе с каталогом; если глубина отличается от настроек, сохраняем её снова
			if (_depth != _settings.Depth)
			{
				SaveDepth(_depth);
			}
		}

		/// <summary>
		///  <see cref="IFolderStorage.GetRelativeFileName(string)"/>
		/// </summary>
		/// <param name="id"></param>
		/// <returns></returns>
		public string GetRelativeFileName(FolderStorageInfo info)
		{
			var directory = ResolveDirectory(info, false);
			if (!Directory.Exists(directory))
				return null;
			// путь от корня хранилища; раньше возвращался только последний каталог
			var relativeDirectory = directory.Length > _rootDirectory.Length ? directory.Substring(_rootDirectory.Length) : string.Empty;
			return Path.Combine(relativeDirectory, info.FileId);
		}

		/// <summary>
		/// Останавливает таймеры журнала и сохраняет ещё не записанные события
		/// </summary>
		public void Dispose()
		{
			_log.Dispose();
		}
	}
}
