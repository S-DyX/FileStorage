using Newtonsoft.Json;
using Service.Registry.Common.Entities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	/// <summary>Asynchronous TCP storage by internal file and optional folder IDs.
	/// A single instance supports concurrent operations. Caller streams remain open.</summary>
	public sealed class AsyncTcpStorageClient : IAsyncDisposable
	{
		private readonly string _host;
		private readonly int _port;
		private readonly int _limit;
		private readonly SemaphoreSlim _slots;
		// Most pools hold a single socket. Grow the backing array only on demand.
		private readonly Queue<TcpClient> _idle = new(1);
		private readonly CancellationTokenSource _stop = new();
		private readonly CancellationToken _lifetime;
		private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _disposed;

		private AsyncTcpStorageClient(TcpClientResponseSettings settings, int limit)
		{
			ArgumentNullException.ThrowIfNull(settings);
			if (string.IsNullOrWhiteSpace(settings.Address)) throw new ArgumentException("Missing address", nameof(settings));
			if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
			_host = settings.Address;
			_port = settings.Port ?? 11581;
			_lifetime = _stop.Token;
			_limit = limit;
			_slots = new SemaphoreSlim(limit, limit);
		}

		/// <summary>Opens one authenticated connection. More connections are opened on demand.</summary>
		public static async Task<AsyncTcpStorageClient> ConnectAsync(TcpClientResponseSettings settings,
			int maxConnections = 4, CancellationToken cancellationToken = default)
		{
			var client = new AsyncTcpStorageClient(settings, maxConnections);
			try
			{
				client._idle.Enqueue(await client.OpenAsync(cancellationToken).ConfigureAwait(false));
				return client;
			}
			catch
			{
				await client.DisposeAsync().ConfigureAwait(false);
				throw;
			}
		}

		private async Task<TcpClient> OpenAsync(CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
			timeout.CancelAfter(TimeSpan.FromSeconds(10));
			var peer = new TcpClient(AddressFamily.InterNetwork);
			try
			{
				peer.NoDelay = true;
				peer.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
				await peer.ConnectAsync(_host, _port, timeout.Token).ConfigureAwait(false);
				await ExchangeAsync(peer, new TcpCommonMessage { Type = TcpMessageType.OpenConnection },
					timeout.Token).ConfigureAwait(false);
				return peer;
			}
			catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
			{
				peer.Dispose();
				throw new TimeoutException("TCP handshake timed out", ex);
			}
			catch
			{
				peer.Dispose();
				throw;
			}
		}

		private bool TryLease(out TcpClient peer)
		{
			lock (_idle) return _idle.TryDequeue(out peer);
		}

		// One lease covers the entire operation, including every chunk of a write.
		private async Task<T> RunAsync<T>(Func<TcpClient, CancellationToken, Task<T>> operation, CancellationToken token)
		{
			if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(AsyncTcpStorageClient));
			using var linked = token.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime) : null;
			var ct = linked?.Token ?? _lifetime;
			await _slots.WaitAsync(ct).ConfigureAwait(false);
			TcpClient peer = null;
			try
			{
				ct.ThrowIfCancellationRequested();
				// Unsolicited bytes or EOF on an idle socket make it unsafe to reuse.
				while (TryLease(out peer))
				{
					if (!peer.Client.Poll(0, SelectMode.SelectRead)) break;
					peer.Dispose();
					peer = null;
				}
				peer ??= await OpenAsync(ct).ConfigureAwait(false);
				T result = await operation(peer, ct).ConfigureAwait(false);
				lock (_idle) _idle.Enqueue(peer);
				peer = null;
				return result;
			}
			finally
			{
				// Never replay a failed request: a write may already have committed.
				peer?.Dispose();
				_slots.Release();
			}
		}

		private static async Task<TcpCommonMessage> ExchangeAsync(TcpClient peer, TcpCommonMessage request,
			CancellationToken token, TcpReadBuffer destination = null, TcpTransfer.UploadBuffer upload = null)
		{
			token.ThrowIfCancellationRequested();
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
			deadline.CancelAfter(TimeSpan.FromSeconds(60));
			request.RequestId = Guid.NewGuid().ToString();
			try
			{
				var stream = peer.GetStream();
				if (request.Type == TcpMessageType.Write)
					await TcpTransfer.SendFrameAsync(stream, request, upload, deadline.Token).ConfigureAwait(false);
				else
				{
					var frame = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(request)).AddHeader();
					await stream.WriteAsync(frame.AsMemory(), deadline.Token).ConfigureAwait(false);
				}
				using var reader = new TcpFrameReader(peer.Client, deadline.Token);
				var reply = await reader.ReadAsync(destination).ConfigureAwait(false);
				if (reply == null || reply.RequestId != request.RequestId)
					throw new InvalidDataException("Unexpected TCP reply");
				TcpResponse.EnsureOk(reply, request.Type.ToString());
				var expected = request.Type == TcpMessageType.OpenConnection ? TcpMessageType.Ok : request.Type;
				if (reply.Type != expected) throw new InvalidDataException("Unexpected TCP reply type");
				if (request.ReadCommand != null && request.Type != TcpMessageType.Delete && reply.ReadCommand == null)
					throw new InvalidDataException("Missing ReadCommand");
				return reply;
			}
			catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
			{
				throw new TimeoutException("TCP request timed out", ex);
			}
		}

		private static TcpCommonMessage Request(TcpMessageType type, string fileId, string storageName,
			string folderId, long offset = 0, long length = 0) => new()
		{
			Type = type,
			ReadCommand = new ReadMessage { FileId = fileId, FolderId = folderId, StorageName = storageName,
				Offset = offset, Length = length }
		};

		/// <summary>Writes the remaining stream using a fresh upload session on each call.</summary>
		public Task SaveBytesAsync(string fileId, Stream input, string storageName = null, string folderId = null,
			CancellationToken cancellationToken = default)
		{
			RequireId(fileId, nameof(fileId));
			ArgumentNullException.ThrowIfNull(input);
			if (!input.CanRead) throw new ArgumentException("Stream is not readable", nameof(input));
			return RunAsync(async (peer, token) =>
			{
				var write = new WriteMessage { FileId = fileId, StorageName = storageName, FolderId = folderId,
					SessionId = Guid.NewGuid().ToString("N") };
				const int block = TcpTransfer.ChunkSize;
				int capacity = input.GetType() == typeof(MemoryStream)
					? (int)Math.Clamp(input.Length - input.Position, 1, block) : block;
				using var source = new TcpTransfer.UploadBuffer(capacity);
				var next = new byte[1];
				int count = 0;
				while (true)
				{
					while (count < capacity)
					{
						int n = await input.ReadAsync(source.Data.AsMemory(count, capacity - count), token).ConfigureAwait(false);
						if (n == 0) break;
						count += n;
					}
					write.IsClose = count < capacity || await input.ReadAsync(next.AsMemory(), token).ConfigureAwait(false) == 0;
					write.Content = source.Data;
					write.BufferCount = count;
					await ExchangeAsync(peer, new TcpCommonMessage { Type = TcpMessageType.Write, WriteCommand = write },
						token, upload: source).ConfigureAwait(false);
					if (write.IsClose) return true;
					source.Data[0] = next[0];
					count = 1;
				}
			}, cancellationToken);
		}

		/// <summary>Writes a byte array without copying the whole file.</summary>
		public async Task SaveBytesAsync(string fileId, byte[] bytes, string storageName = null, string folderId = null,
			CancellationToken cancellationToken = default)
		{
			using var input = new MemoryStream(bytes, false);
			await SaveBytesAsync(fileId, input, storageName, folderId, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>Copies a stored file to the caller's stream, validating each frame before writing.</summary>
		public Task WriteToStreamAsync(string fileId, Stream output, string storageName = null, string folderId = null,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(output);
			if (!output.CanWrite) throw new ArgumentException("Stream is not writable", nameof(output));
			return RunAsync(async (peer, token) =>
			{
				long offset = 0, length = TcpResponse.ReadChunkSize;
				while (offset < length)
				{
					using var buffer = new TcpReadBuffer();
					long take = Math.Min(TcpResponse.ReadChunkSize, length - offset);
					var request = Request(TcpMessageType.Read, fileId, storageName, folderId, offset, take);
					var read = (await ExchangeAsync(peer, request, token, buffer).ConfigureAwait(false)).ReadCommand
						?? throw new InvalidDataException("Missing ReadCommand");
					if (read.Content == null) throw new FileNotFoundException("File not found", fileId);
					int written = await buffer.CopyToAsync(output, read.Content, read.IsPartial ? 0 : offset, token).ConfigureAwait(false);
					if (!read.IsPartial) break;
					if (offset == 0)
					{
						if (written < take && read.Length == take && read.Size <= written) break;
						length = (await ExchangeAsync(peer, Request(TcpMessageType.GetSize, fileId, storageName, folderId),
							token).ConfigureAwait(false)).ReadCommand.Size;
					}
					if (written == 0 && offset < length) throw new EndOfStreamException();
					offset += written;
				}
				return true;
			}, cancellationToken);
		}

		/// <summary>Reads a byte range starting at offset.</summary>
		public Task<byte[]> GetBytesAsync(string fileId, long offset, int count, string storageName = null,
			string folderId = null, CancellationToken cancellationToken = default)
		{
			if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
			if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
			return RunAsync(async (peer, token) =>
			{
				if (count == 0) return Array.Empty<byte>();
				var request = Request(TcpMessageType.Read, fileId, storageName, folderId, offset, count);
				var read = (await ExchangeAsync(peer, request, token).ConfigureAwait(false)).ReadCommand;
				return TcpResponse.GetRange(read, offset, count);
			}, cancellationToken);
		}

		/// <summary>Returns the stored length in bytes.</summary>
		public Task<long> GetSizeAsync(string fileId, string storageName = null, string folderId = null,
			CancellationToken cancellationToken = default) =>
			RunAsync(async (peer, token) => (await ExchangeAsync(peer,
				Request(TcpMessageType.GetSize, fileId, storageName, folderId), token).ConfigureAwait(false)).ReadCommand.Size, cancellationToken);

		/// <summary>Checks whether the given file exists.</summary>
		public Task<bool> ExistsAsync(string fileId, string storageName = null, string folderId = null,
			CancellationToken cancellationToken = default) =>
			RunAsync(async (peer, token) => (await ExchangeAsync(peer,
				Request(TcpMessageType.IsExists, fileId, storageName, folderId), token).ConfigureAwait(false)).ReadCommand.IsExists, cancellationToken);

		/// <summary>Returns the server's file count for the selected storage kind.</summary>
		public Task<long> GetCountAsync(string storageName = null, bool folderStorage = false,
			CancellationToken cancellationToken = default)
		{
			// GetCount uses the presence of FolderId or FileId only to select the service.
			var request = Request(TcpMessageType.GetCount, folderStorage ? null : "0", storageName, folderStorage ? "0" : null);
			return RunAsync(async (peer, token) => (await ExchangeAsync(peer, request, token)
				.ConfigureAwait(false)).ReadCommand.Count, cancellationToken);
		}

		private static string RequireId(string id, string name) =>
			!string.IsNullOrWhiteSpace(id) ? id : throw new ArgumentException("Missing ID", name);

		/// <summary>Deletes a stored file. An empty ID must never become a folder deletion.</summary>
		public Task DeleteAsync(string fileId, string storageName = null, string folderId = null,
			CancellationToken cancellationToken = default) =>
			RunAsync((peer, token) => ExchangeAsync(peer, Request(TcpMessageType.Delete, RequireId(fileId, nameof(fileId)), storageName, folderId),
				token), cancellationToken);

		/// <summary>Moves a file between internal file IDs in the same storage.</summary>
		public Task MoveAsync(string fileId, string toFileId, string storageName = null,
			CancellationToken cancellationToken = default) =>
			MoveCoreAsync(new MoveMessage { FromFileId = RequireId(fileId, nameof(fileId)),
				ToFileId = RequireId(toFileId, nameof(toFileId)), StorageName = storageName }, cancellationToken);

		/// <summary>Moves a file between folders without changing its internal file ID.</summary>
		public Task MoveToFolderAsync(string fileId, string folderId, string toFolderId, string storageName = null,
			CancellationToken cancellationToken = default) =>
			MoveCoreAsync(new MoveMessage { FromFileId = RequireId(fileId, nameof(fileId)), ToFileId = fileId,
				FromFolderId = RequireId(folderId, nameof(folderId)),
				ToFolderId = RequireId(toFolderId, nameof(toFolderId)), StorageName = storageName }, cancellationToken);

		private Task MoveCoreAsync(MoveMessage move, CancellationToken token) =>
			RunAsync((peer, ct) => ExchangeAsync(peer, new TcpCommonMessage { Type = TcpMessageType.Move,
				MoveCommand = move }, ct), token);

		/// <summary>Cancels pending work, drains active operations and releases all sockets.</summary>
		public async ValueTask DisposeAsync()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0)
			{
				await _drained.Task.ConfigureAwait(false);
				return;
			}
			try
			{
				try { _stop.Cancel(); }
				finally
				{
					for (int i = 0; i < _limit; i++) await _slots.WaitAsync().ConfigureAwait(false);
					while (_idle.TryDequeue(out var peer)) peer.Dispose();
					_stop.Dispose();
				}
			}
			finally { _drained.TrySetResult(); }
		}
	}
}
