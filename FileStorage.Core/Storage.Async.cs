using FileStorage.Core.Entities;
using FileStorage.Core.Contracts;
using FileStorage.Core.Helpers;
using FileStorage.Core.Interfaces;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core
{
	public sealed partial class FileStorage
	{
		internal ValueTask<Stream> OpenTcpReadAsync(string id, CancellationToken token) =>
			AsyncDisk.OpenTcpReadAsync(GetFullFileName(id), _fileStorageVirtual, token);

		// The HTTP session owns the staged file until MoveFile consumes it.
		internal Task PublishArrayAsync(string temp, string id, string session, Action<long> reserveArchive,
			UploadHeader header, CancellationToken token)
		{
			var path = GetFullFileName(id, true);
			return TcpUploads.PublishArrayAsync(GetTempFileName(path, session), temp, header,
				(source, hint) => PublishPreparedHttpAsync(source, path, reserveArchive, hint, token), token);
		}

		internal Task PublishHttpAsync(string temp, string id, Action<long> reserveArchive, UploadHeader header, CancellationToken token) =>
			PublishPreparedHttpAsync(temp, GetFullFileName(id, true), reserveArchive, header, token);

		private async Task PublishPreparedHttpAsync(string temp, string path, Action<long> reserveArchive, UploadHeader header, CancellationToken token)
		{
			using var guard = await PathLocks.Logical.EnterAsync(path, token).ConfigureAwait(false);
			var prepared = await AsyncDisk.PrepareAsync(path, temp, _settings.Compression, _localLogger,
				token, header: header, reserveArchive: reserveArchive).ConfigureAwait(false);
			token.ThrowIfCancellationRequested();
			await FilePublication.PublishAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
				path, temp, Path.GetFileName(path), null, false, prepared, token, header.Writer).ConfigureAwait(false);
		}

		internal ValueTask SaveTcpBlockAsync(SaveFileRequest request, CancellationToken token)
		{
			var path = GetFullFileName(request.Id);
			var temp = GetTempFileName(path, request.SessionId);
			return TcpUploads.AppendAsync(path, temp, request, _fileStorageVirtual, _settings.Compression, async header =>
			{
				try
				{
					var prepared = await AsyncDisk.PrepareAsync(path, temp, _settings.Compression, _localLogger,
						token, header: header).ConfigureAwait(false);
					token.ThrowIfCancellationRequested();
					await FilePublication.PublishAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
						path, temp, Path.GetFileName(path), null, false, prepared, token, header.Writer).ConfigureAwait(false);
				}
				finally { FileArchive.TryDelete(temp + FileArchive.Extension + ".tmp"); }
			}, token);
		}

		/// <summary>Сохраняет поток с текущей позиции. Поток остаётся у вызывающей стороны.</summary>
		public Task SaveAsync(Stream input, string id, CancellationToken cancellationToken = default) =>
			SaveStreamAsync(input, id, cancellationToken);

		/// <summary>Сохраняет массив без копирования в промежуточный массив.</summary>
		public async Task SaveAsync(byte[] data, string id, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(data);
			cancellationToken.ThrowIfCancellationRequested();
			if (OperatingSystem.IsWindows() && _fileStorageVirtual is FileStorageVirtual &&
				await FilePublication.TrySaveArrayAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
					GetFullFileName(id, true), null, data, cancellationToken).ConfigureAwait(false))
				return;
			using var input = new MemoryStream(data, 0, data.Length, writable: false, publiclyVisible: true);
			await SaveAsync(input, id, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>Публикует файл после завершения записи и возвращает его идентификатор и размер.</summary>
		public Task<FileToken> SaveStreamAsync(Stream input, string id, CancellationToken cancellationToken = default) =>
			SaveCoreAsync(input, id, false, cancellationToken);

		/// <summary>Вычисляет SHA-1 при потоковой записи с одним проходом по входным данным.</summary>
		public Task<FileToken> SaveAsHashAsync(Stream input, CancellationToken cancellationToken = default) =>
			SaveCoreAsync(input, null, true, cancellationToken);

		/// <summary>Вычисляет SHA-1 и восстанавливает позицию потока, если возможна перемотка.</summary>
		public async Task<string> GetHashAsync(Stream input, CancellationToken cancellationToken = default)
		{
			long position = input.CanSeek ? input.Position : 0;
			using var hash = SHA1.Create();
			try { return (await hash.ComputeHashAsync(input, cancellationToken).ConfigureAwait(false)).GetHashString(); }
			finally { if (input.CanSeek) input.Position = position; }
		}

		private async Task<FileToken> SaveCoreAsync(Stream input, string id, bool hash, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			ArgumentNullException.ThrowIfNull(input);
			var path = hash ? null : GetFullFileName(id, true);
			using var guard = path != null && input.GetType() == typeof(MemoryStream)
				? await PathLocks.Logical.EnterAsync(path, cancellationToken).ConfigureAwait(false) : null;
			var comparison = await RepeatWrite.CheckAsync(_fileStorageVirtual, path, input, true, cancellationToken).ConfigureAwait(false);
			if (comparison.Same) return new FileToken(id, id, comparison.Length);
			var directory = hash ? Directory.CreateDirectory(_rootDirectory).FullName : Path.GetDirectoryName(path);
			var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
			try
			{
				await using var writer = _fileStorageVirtual is FileStorageVirtual ? WindowsRename.TryOpenWriter(temp) : null;
				var digest = await AsyncDisk.StageAsync(input, temp, hash, cancellationToken, writer).ConfigureAwait(false);
				if (hash)
				{
					id = digest;
					path = GetFullFileName(id, true);
				}
				using var commit = guard == null ? await PathLocks.Logical.EnterAsync(path, cancellationToken).ConfigureAwait(false) : null;
				var prepared = await AsyncDisk.PrepareAsync(path, temp, _settings.Compression, _localLogger, cancellationToken, hash, new UploadHeader { Writer = writer, Compared = comparison.Compared }).ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
				await FilePublication.PublishAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
					path, temp, Path.GetFileName(path), null, hash, prepared, cancellationToken, writer).ConfigureAwait(false);
				return new FileToken(id, id, prepared.Length);
			}
			finally
			{
				FileArchive.TryDelete(temp);
				FileArchive.TryDelete(temp + FileArchive.Extension + ".tmp");
			}
		}

		/// <summary>Копирует содержимое, включая архивы, не закрывая выходной поток.</summary>
		public Task CopyToAsync(string id, Stream output, CancellationToken cancellationToken = default) =>
			AsyncDisk.CopyToAsync(GetFullFileName(id), _fileStorageVirtual, output, cancellationToken);

		/// <summary>Читает диапазон с указанного смещения до заполнения буфера или конца файла.</summary>
		public Task<int> ReadAsync(string id, Memory<byte> buffer, long offset = 0, CancellationToken cancellationToken = default) =>
			AsyncDisk.ReadAsync(GetFullFileName(id), _fileStorageVirtual, buffer, offset, cancellationToken);

		/// <summary>Дописывает данные. При отмене прямого добавления возможна частичная запись.</summary>
		public async Task AppendAsync(ReadOnlyMemory<byte> data, string id, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var path = GetFullFileName(id, true);
			using var guard = await PathLocks.Logical.EnterAsync(path, cancellationToken).ConfigureAwait(false);
			long length = await AsyncDisk.AppendAsync(path, _fileStorageVirtual, data, cancellationToken).ConfigureAwait(false);
			_log.Write(EventType.FileSave, id, length, null);
		}
	}

	public sealed partial class FolderStorage
	{
		internal ValueTask<Stream> OpenTcpReadAsync(FolderStorageInfo info, CancellationToken token) =>
			AsyncDisk.OpenTcpReadAsync(GetFullFileName(info), _fileStorageVirtual, token);

		// The HTTP session owns the staged file until MoveFile consumes it.
		internal Task PublishArrayAsync(string temp, FolderStorageInfo info, string session, Action<long> reserveArchive,
			UploadHeader header, CancellationToken token)
		{
			var path = GetFullFileName(info, true);
			return TcpUploads.PublishArrayAsync(GetTempFileName(path, session), temp, header,
				(source, hint) => PublishPreparedHttpAsync(source, path, info, reserveArchive, hint, token), token);
		}

		internal Task PublishHttpAsync(string temp, FolderStorageInfo info, Action<long> reserveArchive, UploadHeader header, CancellationToken token) =>
			PublishPreparedHttpAsync(temp, GetFullFileName(info, true), info, reserveArchive, header, token);

		private async Task PublishPreparedHttpAsync(string temp, string path, FolderStorageInfo info, Action<long> reserveArchive, UploadHeader header, CancellationToken token)
		{
			using var guard = await PathLocks.Logical.EnterAsync(path, token).ConfigureAwait(false);
			var prepared = await AsyncDisk.PrepareAsync(path, temp, _settings.Compression, _localLogger,
				token, header: header, reserveArchive: reserveArchive).ConfigureAwait(false);
			token.ThrowIfCancellationRequested();
			await FilePublication.PublishAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
				path, temp, Path.GetFileName(path), info.FolderId, false, prepared, token, header.Writer).ConfigureAwait(false);
		}

		internal ValueTask SaveTcpBlockAsync(SaveFileRequest request, CancellationToken token)
		{
			var info = new FolderStorageInfo { FileId = request.Id, FolderId = request.FolderId };
			var path = GetFullFileName(info, true);
			var temp = GetTempFileName(path, request.SessionId);
			return TcpUploads.AppendAsync(path, temp, request, _fileStorageVirtual, _settings.Compression, async header =>
			{
				try
				{
					var prepared = await AsyncDisk.PrepareAsync(path, temp, _settings.Compression, _localLogger,
						token, header: header).ConfigureAwait(false);
					token.ThrowIfCancellationRequested();
					await FilePublication.PublishAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
						path, temp, Path.GetFileName(path), info.FolderId, false, prepared, token, header.Writer).ConfigureAwait(false);
				}
				finally { FileArchive.TryDelete(temp + FileArchive.Extension + ".tmp"); }
			}, token);
		}

		/// <summary>Сохраняет поток с текущей позиции. Поток остаётся у вызывающей стороны.</summary>
		public Task SaveAsync(Stream input, FolderStorageInfo info, CancellationToken cancellationToken = default) =>
			SaveStreamAsync(input, info, cancellationToken);

		/// <summary>Сохраняет массив без копирования в промежуточный массив.</summary>
		public async Task SaveAsync(byte[] data, FolderStorageInfo info, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(data);
			cancellationToken.ThrowIfCancellationRequested();
			if (OperatingSystem.IsWindows() && _fileStorageVirtual is FileStorageVirtual &&
				await FilePublication.TrySaveArrayAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
					GetFullFileName(info, true), info.FolderId, data, cancellationToken).ConfigureAwait(false))
				return;
			using var input = new MemoryStream(data, 0, data.Length, writable: false, publiclyVisible: true);
			await SaveAsync(input, info, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>Публикует файл после завершения записи и возвращает его идентификатор и размер.</summary>
		public async Task<FileToken> SaveStreamAsync(Stream input, FolderStorageInfo info, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			ArgumentNullException.ThrowIfNull(input);
			info = new FolderStorageInfo { FileId = info.FileId, FolderId = info.FolderId };
			var path = GetFullFileName(info, true);
			using var guard = path != null && input.GetType() == typeof(MemoryStream)
				? await PathLocks.Logical.EnterAsync(path, cancellationToken).ConfigureAwait(false) : null;
			var comparison = await RepeatWrite.CheckAsync(_fileStorageVirtual, path, input, true, cancellationToken).ConfigureAwait(false);
			if (comparison.Same) return new FileToken(info.FileId, info.FileId, comparison.Length);
			var directory = Path.GetDirectoryName(path);
			var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
			try
			{
				await using var writer = _fileStorageVirtual is FileStorageVirtual ? WindowsRename.TryOpenWriter(temp) : null;
				await AsyncDisk.StageAsync(input, temp, false, cancellationToken, writer).ConfigureAwait(false);
				using var commit = guard == null ? await PathLocks.Logical.EnterAsync(path, cancellationToken).ConfigureAwait(false) : null;
				var prepared = await AsyncDisk.PrepareAsync(path, temp, _settings.Compression, _localLogger, cancellationToken, header: new UploadHeader { Writer = writer, Compared = comparison.Compared }).ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
				await FilePublication.PublishAsync(_fileStorageVirtual, _log, _settings.Compression, _localLogger,
					path, temp, Path.GetFileName(path), info.FolderId, false, prepared, cancellationToken, writer).ConfigureAwait(false);
				return new FileToken(info.FileId, info.FileId, prepared.Length);
			}
			finally
			{
				FileArchive.TryDelete(temp);
				FileArchive.TryDelete(temp + FileArchive.Extension + ".tmp");
			}
		}

		/// <summary>Копирует содержимое, включая архивы, не закрывая выходной поток.</summary>
		public Task CopyToAsync(FolderStorageInfo info, Stream output, CancellationToken cancellationToken = default) =>
			AsyncDisk.CopyToAsync(GetFullFileName(info), _fileStorageVirtual, output, cancellationToken);

		/// <summary>Читает диапазон с указанного смещения до заполнения буфера или конца файла.</summary>
		public Task<int> ReadAsync(FolderStorageInfo info, Memory<byte> buffer, long offset = 0, CancellationToken cancellationToken = default) =>
			AsyncDisk.ReadAsync(GetFullFileName(info), _fileStorageVirtual, buffer, offset, cancellationToken);

		/// <summary>Дописывает данные. При отмене прямого добавления возможна частичная запись.</summary>
		public async Task AppendAsync(ReadOnlyMemory<byte> data, FolderStorageInfo info, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var path = GetFullFileName(info, true);
			var fileId = info.FileId;
			var folderId = info.FolderId;
			using var guard = await PathLocks.Logical.EnterAsync(path, cancellationToken).ConfigureAwait(false);
			long length = await AsyncDisk.AppendAsync(path, _fileStorageVirtual, data, cancellationToken).ConfigureAwait(false);
			_log.Write(EventType.FileSave, fileId, length, folderId);
		}
	}
}
