using FileStorage.Core;
using FileStorage.Core.Contracts;
using FileStorage.Core.Interfaces;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Text;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Impl.Connections
{
	public sealed class MessageProcessingService : IMessageProcessingService
	{
		/// <summary>
		/// Наибольший файл, который можно прочитать по TCP целиком (без Length). Файлы большего размера читаются частями.
		/// </summary>
		public const long MaxWholeFileReadSize = 16 * 1024 * 1024;

		/// <summary>
		/// Чтения и записи с содержимым больше этого размера пишутся в журнал с адресом клиента.
		/// Текущий клиент читает частями по 1 МБ и пишет до 256 КиБ за раз, так что в журнал попадают
		/// в основном старые клиенты, передающие файл целиком.
		/// </summary>
		private const long LargeContentSize = 1024 * 1024;

		// Внешняя служба или фабрика вправе сохранить ссылку на массив после SaveById.
		private readonly FileStorageService _tcpFiles;
		private readonly FolderStorageService _tcpFolders;
		internal bool CanPoolWrites => (_fileStorageService == null || _tcpFiles != null) &&
			(_folderStorageService == null || _tcpFolders != null);

		private readonly ITcpClientRegistry _tcpClientRegistry;
		private readonly ILocalLogger _localLogger;
		private readonly Encoding _encoding;
		private readonly IFolderStorageService _folderStorageService;
		private readonly IFolderStorageFactory _folderStorageFactory;
		private readonly IFileStorageService _fileStorageService;
		private readonly IFileStorageFactory<string> _fileStorageFactory;
		private readonly object _lockLast = new object();

		public MessageProcessingService(
			ITcpClientRegistry tcpClientRegistry,
			IFolderStorageFactory folderStorageService,
			IFolderStorageService folderStorageFactory,
			ILocalLogger localLogger,
			IFileStorageFactory<string> fileStorageFactory,
			IFileStorageService fileStorageService)
		{
			_tcpClientRegistry = tcpClientRegistry;
			_folderStorageService = folderStorageFactory;
			_folderStorageFactory = folderStorageService;

			_localLogger = localLogger;
			_fileStorageFactory = fileStorageFactory;
			_fileStorageService = fileStorageService;
			if (fileStorageService?.GetType() == typeof(FileStorageService) && fileStorageService is FileStorageService { UsesBuiltInStorage: true } files)
				_tcpFiles = files;
			if (_folderStorageService?.GetType() == typeof(FolderStorageService) && _folderStorageService is FolderStorageService { UsesBuiltInStorage: true } folders)
				_tcpFolders = folders;
			_encoding = Encoding.UTF8;

		}


		public ProcessingResponse Process(byte[] bytes, IWebSocketContainer from)
		{
			_localLogger.Info($"Receive: {bytes.Length}");
			return Process(bytes.GetCommands(), from);
		}

		/// <summary>
		/// Обрабатывает все команды пачки. Раньше обрабатывалась только первая, остальные терялись.
		/// Возвращает первый непустой ответ; если его нет, а при обработке была ошибка, — ответ с ошибкой.
		/// </summary>
		public ProcessingResponse Process(IReadOnlyList<string> commands, IWebSocketContainer from) =>
			ProcessBatch(commands, from, false);

		internal ProcessingResponse Handshake(byte[] frame) => ProcessBatch(frame.GetCommands(), null, true);

		private ProcessingResponse ProcessBatch(IReadOnlyList<string> commands, IWebSocketContainer from, bool handshake)
		{
			ProcessingResponse response = null;
			TcpCommonMessage error = null;
			var processedAny = false;
			foreach (var command in commands)
			{
				if (string.IsNullOrWhiteSpace(command))
					continue;
				processedAny = true;
				TcpCommonMessage message = null;
				try
				{
					message = MapData(command);
					if (message.Type == TcpMessageType.OpenConnection)
					{
						response ??= new ProcessingResponse { Id = message.RequestId, Type = message.Type, Status = ResponseStatus.Ok };
						continue;
					}
					// До регистрации соединения нет владельца загрузки и лимита операций.
					if (handshake)
						throw new InvalidDataException("Expected OpenConnection");
					var reply = ProcessSingleCommand(from, message);
					if (reply != null)
						from.Broadcast(reply);
				}
				catch (Exception e)
				{
					error = CommandError(message, e);
				}
			}

			if (response != null || (processedAny && error == null))
				return response;

			// как и раньше: без команд или при ошибке — ответ с сериализованным сообщением
			return new ProcessingResponse()
			{
				Bytes = GetBytes(error)
			};
		}

		// Сетевой цикл отправляет ответ до чтения следующей команды.
		internal TcpCommonMessage ParseCommand((string Json, byte[] Content, int Count) command, out TcpCommonMessage error)
		{
			try
			{
				var message = MapData(command.Json);
				if (command.Content != null && message.WriteCommand != null)
					message.WriteCommand.Content = command.Content;
				error = null;
				return message;
			}
			catch (Exception ex)
			{
				error = CommandError(null, ex);
				return null;
			}
		}

		internal async ValueTask<(TcpCommonMessage Reply, Stream Input, int Count)> ProcessCommandAsync(
			TcpCommonMessage message, int? payloadLength, TcpClientContainer from, CancellationToken token)
		{
			Stream content = null;
			int count = 0;
			try
			{
				var write = message.WriteCommand;
				if (message.Type == TcpMessageType.Write && write != null && !string.IsNullOrEmpty(write.FileId) &&
					(string.IsNullOrEmpty(write.FolderId) ? _tcpFiles != null : _tcpFolders != null))
				{
					LogLargeContent(from, message, "Write", payloadLength ?? write.Content?.LongLength ?? 0);
					var request = new SaveFileRequest
					{
						Id = write.FileId, FolderId = write.FolderId, SessionId = write.SessionId,
						Bytes = write.Content, BufferCount = payloadLength, Close = write.IsClose, Uploads = from.Uploads
					};
					if (string.IsNullOrEmpty(write.FolderId))
						await _tcpFiles.TcpStorage(write.StorageName).SaveTcpBlockAsync(request, token).ConfigureAwait(false);
					else
						await _tcpFolders.TcpStorage(write.StorageName).SaveTcpBlockAsync(request, token).ConfigureAwait(false);
					write.Content = null;
					return (new TcpCommonMessage { RequestId = message.RequestId, Type = message.Type,
						ReadCommand = message.ReadCommand, WriteCommand = write }, null, 0);
				}

				// Стороннему обработчику и старому пути нужен массив точной длины.
				if (write?.Content != null && payloadLength is int size && size != write.Content.Length)
					write.Content = write.Content.AsSpan(0, size).ToArray();
				var read = message.ReadCommand;
				if (message.Type != TcpMessageType.Read || read == null ||
					(string.IsNullOrEmpty(read.FolderId) && string.IsNullOrEmpty(read.FileId)))
					return (ProcessSingleCommand(from, message), null, 0);

				bool partial = read.Length > 0;
				if (!partial && WholeReadError(from, message) is { } error)
					return (error, null, 0);

				if (string.IsNullOrEmpty(read.FolderId))
					content = _tcpFiles == null ? _fileStorageService.GetStream(read.FileId, read.StorageName)
						: await _tcpFiles.TcpStorage(read.StorageName).OpenTcpReadAsync(read.FileId, token).ConfigureAwait(false);
				else
				{
					var info = GetFolderStorageInfo(read);
					content = _tcpFolders == null ? _folderStorageService.GetStream(info)
						: await _tcpFolders.TcpStorage(read.StorageName).OpenTcpReadAsync(info, token).ConfigureAwait(false);
				}
				read.IsPartial = partial;
				read.Content = null;
				if (content != null)
				{
					long offset = partial ? read.Offset : 0;
					if (offset < 0)
						throw new ArgumentOutOfRangeException(nameof(read.Offset));
					long available = Math.Max(0, content.Length - offset);
					long length = partial ? Math.Min(read.Length, available) : available;
					if (!partial && length > MaxWholeFileReadSize)
						throw new IOException("File size changed during read");
					if (length > (int.MaxValue / 4L) * 3)
						throw new IOException("Requested range exceeds TCP frame capacity");
					count = (int)length;
					if (count > 0)
						content.Position = offset;
					read.Content = Array.Empty<byte>();
					LogLargeContent(from, message, "Read", count);
				}
				return (new TcpCommonMessage
				{
					RequestId = message.RequestId, Type = message.Type, ReadCommand = read,
					WriteCommand = message.WriteCommand
				}, content, count);
			}
			catch (Exception ex)
			{
				if (content != null) await content.DisposeAsync().ConfigureAwait(false);
				token.ThrowIfCancellationRequested();
				return (CommandError(message, ex), null, 0);
			}
		}

		private TcpCommonMessage CommandError(TcpCommonMessage message, Exception ex)
		{
			var error = message ?? new TcpCommonMessage();
			if (error.ReadCommand != null)
				error.ReadCommand.Content = null;
			if (error.WriteCommand != null)
				error.WriteCommand.Content = null;
			error.Error = new ErrorChatMessage { Error = ex.Message };
			error.Type = TcpMessageType.InternalServerError;
			_localLogger?.Error($"{error.RequestId};{ex.Message}", ex);
			return error;
		}

		private TcpCommonMessage ProcessSingleCommand(IWebSocketContainer @from,
			TcpCommonMessage message)
		{
			var messageReadCommand = message.ReadCommand;
			var tcpCommonMessage = new TcpCommonMessage()
			{
				RequestId = message.RequestId,
				Type = message.Type,
				ReadCommand = messageReadCommand,
				WriteCommand = message.WriteCommand,
			};

			switch (message?.Type)
			{
				case TcpMessageType.Ping:
					return null;
				case TcpMessageType.IsExists:
					if (messageReadCommand == null)
						return MissingCommand(message.RequestId);

					if (!string.IsNullOrEmpty(messageReadCommand.FolderId))
					{
						var info = GetFolderStorageInfo(messageReadCommand);
						tcpCommonMessage.ReadCommand.IsExists = _folderStorageService.Exists(info);
						return tcpCommonMessage;
					}
					else if (!string.IsNullOrEmpty(messageReadCommand.FileId))
					{
						tcpCommonMessage.ReadCommand.IsExists = _fileStorageService.Exists(messageReadCommand.FileId, messageReadCommand.StorageName);
						return tcpCommonMessage;
					}

					break;
				case TcpMessageType.Read:
					if (messageReadCommand == null)
						return MissingCommand(message.RequestId);

					{
						// Length > 0 — чтение части файла (Offset/Length); иначе файл целиком, если он не больше
						// MaxWholeFileReadSize. Признак IsPartial сообщает клиенту, что вернулась только запрошенная часть.
						var partial = messageReadCommand.Length > 0;
						var length = (int)Math.Min(messageReadCommand.Length, int.MaxValue);
						if (!partial && WholeReadError(@from, message) is { } error)
							return error;
						if (!string.IsNullOrEmpty(messageReadCommand.FolderId))
						{
							var info = GetFolderStorageInfo(messageReadCommand);
							tcpCommonMessage.ReadCommand.Content = partial
								? _folderStorageService.GetBytesOffset(info, messageReadCommand.Offset, length)
								: _folderStorageService.GetBytes(info);
							tcpCommonMessage.ReadCommand.IsPartial = partial;
							LogLargeContent(@from, message, "Read", tcpCommonMessage.ReadCommand.Content?.LongLength ?? 0);
							return tcpCommonMessage;
						}
						else if (!string.IsNullOrEmpty(messageReadCommand.FileId))
						{
							tcpCommonMessage.ReadCommand.Content = partial
								? _fileStorageService.GetBytesOffset(messageReadCommand.FileId, messageReadCommand.Offset, length, messageReadCommand.StorageName)
								: _fileStorageService.GetBytes(messageReadCommand.FileId, messageReadCommand.StorageName);
							tcpCommonMessage.ReadCommand.IsPartial = partial;
							LogLargeContent(@from, message, "Read", tcpCommonMessage.ReadCommand.Content?.LongLength ?? 0);
							return tcpCommonMessage;
						}
					}
					break;
				case TcpMessageType.IsExistsByExternalId:
					if (messageReadCommand == null)
						return MissingCommand(message.RequestId);

					if (!string.IsNullOrEmpty(messageReadCommand.FolderId))
					{
						var info = GetFolderStorageInfo(messageReadCommand);
						tcpCommonMessage.ReadCommand.FileId = _folderStorageService.GetExistIdByExternal(info.FolderId, info.FileId, messageReadCommand.StorageName);
						return tcpCommonMessage;
					}
					else if (!string.IsNullOrEmpty(messageReadCommand.FileId))
					{
						tcpCommonMessage.ReadCommand.FileId = _fileStorageService.GetExistIdByExternal(messageReadCommand.FileId, messageReadCommand.StorageName);
						return tcpCommonMessage;
					}
					break;
				case TcpMessageType.GetSize:
					if (messageReadCommand == null)
						return MissingCommand(message.RequestId);

					if (!string.IsNullOrEmpty(messageReadCommand.FolderId))
					{
						var info = GetFolderStorageInfo(messageReadCommand);
						tcpCommonMessage.ReadCommand.Size = _folderStorageService.GetSize(info);
						return tcpCommonMessage;
					}
					else if (!string.IsNullOrEmpty(messageReadCommand.FileId))
					{
						tcpCommonMessage.ReadCommand.Size = _fileStorageService.GetSize(messageReadCommand.FileId, messageReadCommand.StorageName);
						return tcpCommonMessage;
					}
					break;
				case TcpMessageType.GetCount:
					if (messageReadCommand == null)
						return MissingCommand(message.RequestId);

					if (!string.IsNullOrEmpty(messageReadCommand.FolderId))
					{
						tcpCommonMessage.ReadCommand.Count = _folderStorageService.GetCount(messageReadCommand.StorageName);
						return tcpCommonMessage;
					}
					else if (!string.IsNullOrEmpty(messageReadCommand.FileId))
					{
						tcpCommonMessage.ReadCommand.Count = _fileStorageService.GetCount(messageReadCommand.StorageName);
						return tcpCommonMessage;
					}
					break;

				case TcpMessageType.Move:
					var moveCommand = message.MoveCommand;
					if (moveCommand == null)
						return MissingCommand(message.RequestId);

					if (!string.IsNullOrEmpty(moveCommand.FromFolderId))
					{ 
						_folderStorageService.Move(moveCommand.ToFolderId, moveCommand.FromFolderId, moveCommand.FromFileId, moveCommand.StorageName);
						return tcpCommonMessage;
					}
					else if (!string.IsNullOrEmpty(moveCommand.FromFileId))
					{
						_fileStorageService.Move(moveCommand.FromFileId, moveCommand.ToFileId, moveCommand.StorageName);
						return tcpCommonMessage;
					}
					break;
				case TcpMessageType.Delete:
					if (messageReadCommand == null)
						return MissingCommand(message.RequestId);

					if (!string.IsNullOrEmpty(messageReadCommand.FolderId))
					{
						var info = GetFolderStorageInfo(messageReadCommand);
						_folderStorageService.Delete(info);
						return tcpCommonMessage;
					}
					else if (!string.IsNullOrEmpty(messageReadCommand.FileId))
					{
						_fileStorageService.Delete(messageReadCommand.FileId, messageReadCommand.StorageName);
						return tcpCommonMessage;
					}
					break;
				case TcpMessageType.Write:
					var messageWriteCommand = message.WriteCommand;
					if (messageWriteCommand == null)
						return MissingCommand(message.RequestId);

					LogLargeContent(@from, message, "Write", messageWriteCommand.Content?.LongLength ?? 0);
					if (!string.IsNullOrEmpty(messageWriteCommand.FolderId))
					{
						_folderStorageService.SaveById(new FileBatchRequest()
						{
							Uploads = (@from as TcpClientContainer)?.Uploads,
							StorageName = messageWriteCommand.StorageName,
							FolderId = messageWriteCommand.FolderId,
							SessionId = messageWriteCommand.SessionId,
							Bytes = messageWriteCommand.Content,
							Close = messageWriteCommand.IsClose,
							Id = messageWriteCommand.FileId,
						});
						tcpCommonMessage.WriteCommand.Content = null;
						return tcpCommonMessage;
					}
					else if (!string.IsNullOrEmpty(messageWriteCommand.FileId))
					{
						_fileStorageService.SaveById(new FileBatchRequest()
						{
							Uploads = (@from as TcpClientContainer)?.Uploads,
							StorageName = messageWriteCommand.StorageName,
							FolderId = messageWriteCommand.FolderId,
							SessionId = messageWriteCommand.SessionId,
							Bytes = messageWriteCommand.Content,
							Close = messageWriteCommand.IsClose,
							Id = messageWriteCommand.FileId,
						});
						tcpCommonMessage.WriteCommand.Content = null;
						return tcpCommonMessage;
					}

					break;
			}

			return null;
		}

		/// <summary>
		/// Отказывает в чтении целиком файла больше MaxWholeFileReadSize: отвечает BadRequest и пишет в журнал
		/// адрес клиента.
		/// </summary>
		private TcpCommonMessage WholeReadError(IWebSocketContainer @from, TcpCommonMessage message)
		{
			var command = message.ReadCommand;
			long size;
			string name;
			if (!string.IsNullOrEmpty(command.FolderId))
			{
				size = _folderStorageService.GetSize(GetFolderStorageInfo(command));
				name = $"{command.FolderId}/{command.FileId}";
			}
			else if (!string.IsNullOrEmpty(command.FileId))
			{
				size = _fileStorageService.GetSize(command.FileId, command.StorageName);
				name = command.FileId;
			}
			else
			{
				return null;
			}

			if (size <= MaxWholeFileReadSize)
				return null;

			_localLogger?.Error($"Tcp client {@from?.RemoteEndPoint}: whole file read rejected, {name} ({command.StorageName}) is {size} bytes, limit {MaxWholeFileReadSize}; RequestId {message.RequestId}");
			return new TcpCommonMessage()
			{
				RequestId = message.RequestId,
				Type = TcpMessageType.BadRequest,
				Error = new ErrorChatMessage()
				{
					Error = $"File is {size} bytes, whole file read is limited to {MaxWholeFileReadSize} bytes: read it in parts (Offset/Length)"
				}
			};
		}

		private void LogLargeContent(IWebSocketContainer @from, TcpCommonMessage message, string operation, long contentLength)
		{
			if (contentLength <= LargeContentSize)
				return;
			var fileId = message.ReadCommand?.FileId ?? message.WriteCommand?.FileId;
			var folderId = message.ReadCommand?.FolderId ?? message.WriteCommand?.FolderId;
			var storageName = message.ReadCommand?.StorageName ?? message.WriteCommand?.StorageName;
			_localLogger?.Info($"Large tcp {operation}: client {@from?.RemoteEndPoint}, {contentLength} bytes, file {folderId}/{fileId} ({storageName}), RequestId {message.RequestId}");
		}

		private static TcpCommonMessage MissingCommand(string requestId)
		{
			return new TcpCommonMessage
			{
				RequestId = requestId,
				Type = TcpMessageType.BadRequest,
				Error = new ErrorChatMessage { Error = "ReadCommand is empty" }
			};
		}

		private FolderStorageInfo GetFolderStorageInfo(WriteMessage message)
		{
			var folderStorageInfo = new FolderStorageInfo()
			{
				FileId = message.FileId,
				FolderId = message.FolderId,
				StorageName = message.StorageName
			};
			return folderStorageInfo;
		}
		private FolderStorageInfo GetFolderStorageInfo(ReadMessage message)
		{
			var folderStorageInfo = new FolderStorageInfo()
			{
				FileId = message.FileId,
				FolderId = message.FolderId,
				StorageName = message.StorageName
			};
			return folderStorageInfo;
		}
		private TcpCommonMessage MapData(string data)
		{
			//_localLogger?.Info(data); 
			var message = TcpJson.Deserialize<TcpCommonMessage>(data);
			if (_localLogger.IsInfoEnabled) _localLogger.Info($"Start: {message.RequestId}");


			return message;
		}


		private byte[] GetBytes(TcpCommonMessage response)
		{

			var serializeObject = response.SerializeObject();
			var resultBytes = _encoding.GetBytes(serializeObject);

			// Раньше в лог писался весь ответ, включая содержимое файла в base64: огромные строки на каждый ответ.
			_localLogger.Info($"Processed: {response?.RequestId}, Bytes:{resultBytes.Length}");
			return resultBytes;
		}






	}
}
