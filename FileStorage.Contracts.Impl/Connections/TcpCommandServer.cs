using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace FileStorage.Contracts.Impl.Connections
{
	public class TcpCommandServer : IDisposable
	{
		private readonly IFileStorageSettings _settings;
		private readonly ITcpClientRegistry _clientRegistry;
		private readonly IMessageProcessingService _messageProcessingService;
		private readonly ILocalLogger _localLogger;
		private readonly TcpListener _serverSocket;
		private readonly object _sync = new object();
		private CancellationTokenSource _lifetime;
		private bool _disposed;
		private const int MaxPendingHandshakes = 32;
		public TcpCommandServer(IFileStorageSettings settings,
			ITcpClientRegistry clientRegistry,
			IMessageProcessingService messageProcessingService,
			ILocalLogger localLogger)
		{
			_settings = settings;
			_clientRegistry = clientRegistry;
			_messageProcessingService = messageProcessingService;
			_localLogger = localLogger;
			_serverSocket = new TcpListener(IPAddress.Parse(_settings.Connection.Tcp.Address), _settings.Connection.Tcp.Port);
		}

		public void Start() => StartAsync().GetAwaiter().GetResult();

		public async Task StartAsync()
		{
			using var lifetime = new CancellationTokenSource();
			lock (_sync)
			{
				if (_disposed)
					throw new ObjectDisposedException(nameof(TcpCommandServer));
				if (_lifetime != null)
					return;
				_serverSocket.Start();
				_lifetime = lifetime;
			}

			try
			{
				await ListenAsync(lifetime.Token).ConfigureAwait(false);
			}
			finally
			{
				lock (_sync)
				{
					_serverSocket.Stop();
					_lifetime = null;
				}
			}
		}

		private async Task ListenAsync(CancellationToken stopping)
		{
			_localLogger?.Info($"Start tcp server {_settings.Connection.Tcp.Address}:{_settings.Connection.Tcp.Port}");
			var pending = new List<Task>();
			try
			{
				while (!stopping.IsCancellationRequested)
				{
					pending.RemoveAll(task => task.IsCompleted);
					if (pending.Count >= MaxPendingHandshakes)
					{
						await Task.WhenAny(pending).ConfigureAwait(false);
						continue;
					}

					try
					{
						var client = await _serverSocket.AcceptTcpClientAsync(stopping).ConfigureAwait(false);
						pending.Add(HandleClientAsync(client, stopping));
					}
					catch (SocketException ex) when (!stopping.IsCancellationRequested)
					{
						_localLogger?.Error(ex.Message, ex);
						await Task.Delay(100, stopping).ConfigureAwait(false);
					}
				}
			}
			catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
			finally
			{
				await Task.WhenAll(pending).ConfigureAwait(false);
				Task completion;
				lock (_sync)
					completion = (_clientRegistry as TcpClientRegistry)?.Completion ?? Task.CompletedTask;
				await completion.ConfigureAwait(false);
			}
		}

		private async Task HandleClientAsync(TcpClient client, CancellationToken stopping)
		{
			bool transferred = false;
			var limits = TcpWorkLimits.For(_messageProcessingService);
			bool reserved = false;
			try
			{
				using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
				deadline.CancelAfter(TimeSpan.FromSeconds(10));
				client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
				// Leave SO_RCVBUF at the OS default so idle peers do not need a large fixed receive window.
				client.NoDelay = true;
				var stream = client.GetStream();

				// Читаем ровно первый кадр. Следующий может уже находиться в сокете.
				var header = new byte[5];
				await ReadFullyAsync(stream, header, deadline.Token).ConfigureAwait(false);
				int size = BitConverter.ToInt32(header, 1);
				if (header[0] != '@' || size < 0 || size > TcpFrameReader.MaxFrameSize)
					throw new InvalidDataException("Invalid TCP frame header");
				if (size + 6 > TcpFrameReader.InitialBufferSize)
				{
					await limits.LargeFrames.WaitAsync(deadline.Token).ConfigureAwait(false);
					reserved = true;
				}
				var frame = new byte[size + 6];
				header.CopyTo(frame, 0);
				await ReadFullyAsync(stream, frame.AsMemory(5), deadline.Token).ConfigureAwait(false);
				if (frame[^1] != '#')
					throw new InvalidDataException("Invalid TCP frame terminator");

				var response = _messageProcessingService is MessageProcessingService service
					? service.Handshake(frame)
					: _messageProcessingService.Process(frame, null);
				if (response == null)
					return;
				var opening = response.Type == TcpMessageType.OpenConnection;
				var bytes = !opening ? response.Bytes : Encoding.UTF8.GetBytes(
					JsonConvert.SerializeObject(new TcpCommonMessage
					{
						RequestId = response.Id,
						Type = TcpMessageType.Ok,
						UtcNow = DateTime.UtcNow
					}));
				if (bytes != null)
					await stream.WriteAsync(bytes.AddHeader(), deadline.Token).ConfigureAwait(false);
				// Запускаем обработку только после отправки подтверждения. Клиент мог уже прислать команды.
				if (opening)
				{
					lock (_sync)
					{
						deadline.Token.ThrowIfCancellationRequested();
						var owner = _clientRegistry.AddCommand(client, stream, string.Empty, _messageProcessingService);
						transferred = owner != null;
					}
				}
			}
			catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
			{
				_localLogger?.Error("TCP handshake timed out");
			}
			catch (Exception ex)
			{
				if (!stopping.IsCancellationRequested)
					_localLogger?.Error(ex.Message, ex);
			}
			finally
			{
				if (reserved)
					limits.LargeFrames.Release();
				if (!transferred)
				{
					client.Dispose();
				}
			}
		}

		private static async Task ReadFullyAsync(NetworkStream stream, Memory<byte> data, CancellationToken token)
		{
			while (!data.IsEmpty)
			{
				int read = await stream.ReadAsync(data, token).ConfigureAwait(false);
				if (read == 0)
					throw new EndOfStreamException("TCP connection closed during handshake");
				data = data.Slice(read);
			}
		}

		public void Stop()
		{
			lock (_sync)
			{
				_lifetime?.Cancel();
				_clientRegistry.Stop();
			}
		}

		public void Dispose()
		{
			lock (_sync)
			{
				if (_disposed)
					return;
				_disposed = true;
				Stop();
				_clientRegistry.Dispose();
			}
		}
	}
}
