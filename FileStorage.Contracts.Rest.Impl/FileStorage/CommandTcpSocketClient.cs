using Newtonsoft.Json;
using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace FileStorage.Contracts.Rest.Impl.FileStorage
{
	public sealed class CommandTcpSocketClient : IDisposable
	{
		private string _ip;
		private readonly int _port;
		private TcpClient _clientSocket;
		private bool _stopped;
		private Timer _ping;
		private readonly object _sync = new object();

		public CommandTcpSocketClient(int port)
		{
			_port = port;
		}

		public bool IsConnected => _clientSocket?.Connected == true;

		private bool _isAuth;

		public delegate void ReceiveMessage(TcpCommonMessage message);
		public event ReceiveMessage EventSentMessage;



		private void Ping(object state)
		{
			if (!Monitor.TryEnter(_sync))
				return;
			try
			{
				if (!_stopped && _isAuth && IsConnected && _lastSend < DateTime.UtcNow.AddSeconds(-5))
					Send(new TcpCommonMessage { Type = TcpMessageType.Ping }, true);
			}
			catch
			{
				Disconnect();
			}
			finally
			{
				Monitor.Exit(_sync);
			}
		}

		public void Connect(string ip)
		{
			lock (_sync)
			{
				_ip = ip;
				Auth();
			}
		}

		private void Auth()
		{
			lock (_sync)
			{
				if (_isAuth && IsConnected)
					return;
				Disconnect();
				try
				{
					AuthLocal();
					_isAuth = true;
					_lastSend = DateTime.UtcNow;
					_ping = new Timer(Ping, null, 5000, 1000);
				}
				catch
				{
					Disconnect();
					throw;
				}
			}
		}

		private void AuthLocal()
		{
			Connect();

			var authMessage = new TcpCommonMessage()
			{
				RequestId = Guid.NewGuid().ToString(),
				Type = TcpMessageType.OpenConnection,
			};
			var bytes = authMessage.GetCommonMessage();
			_clientSocket.Client.SendBytes(bytes);
			// ждём ответ именно на рукопожатие
			GetMessage(authMessage.RequestId);
		}
		private DateTime _lastSend = DateTime.UtcNow;

		public TcpCommonMessage GetMessage(string requestId, int timeout = 10000) =>
			GetMessage(requestId, timeout, null);

		private TcpCommonMessage GetMessage(string requestId, int timeout, TcpReadBuffer destination)
		{
			var socket = _clientSocket?.Client ?? throw new TimeoutException();
			using var reader = new TcpFrameReader(socket, timeout);
			try
			{
				while (true)
				{
					var message = reader.Read(destination);
					if (message != null && message.RequestId == requestId)
						return message;
					destination?.Dispose();
				}
			}
			catch
			{
				// После обрыва посреди Base64 продолжать с середины кадра нельзя.
				if (reader.InFrame)
					Disconnect();
				throw;
			}
		}

		public void Connect(bool retry = true)
		{
			lock (_sync)
			{
				if (_stopped)
					throw new ObjectDisposedException(nameof(CommandTcpSocketClient));
				if (IsConnected)
					return;

				Disconnect();
				using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
				try
				{
					_clientSocket = new TcpClient(AddressFamily.InterNetwork);
					_clientSocket.ReceiveBufferSize = 128 * 1024;
					_clientSocket.SendBufferSize = 384 * 1024;
					_clientSocket.NoDelay = true;
					_clientSocket.ReceiveTimeout = 700;
					_clientSocket.SendTimeout = 1000;
					using (timeout.Token.Register(_clientSocket.Dispose))
					{
						_clientSocket.Connect(_ip, _port);
						timeout.CancelAfter(Timeout.Infinite);
						timeout.Token.ThrowIfCancellationRequested();
					}
				}
				catch (Exception ex) when (timeout.IsCancellationRequested)
				{
					Disconnect();
					throw new TimeoutException("TCP connection timed out", ex);
				}
				catch
				{
					Disconnect();
					throw;
				}
			}
		}

		public void Send(TcpCommonMessage message, bool isAuth = false)
		{
			if (!isAuth || !IsConnected)
			{
				Auth();
			}

			// Обработчики событий и пользовательские конвертеры получают самостоятельный массив.
			var sent = EventSentMessage;
			if (sent != null || JsonConvert.DefaultSettings != null)
				message?.WriteCommand?.MaterializeContent();
			if (message?.Type == TcpMessageType.Write && message.WriteCommand?.Content?.Length <= TcpTransfer.ChunkSize)
			{
				lock (_clientSocket.Client)
					TcpTransfer.SendFrame(_clientSocket.GetStream(), message);
				_lastSend = DateTime.UtcNow;
			}
			else
				Send(JsonConvert.SerializeObject(message));
			sent?.Invoke(message);
		}

		public void Send(string command)
		{
			var bytes = System.Text.Encoding.UTF8.GetBytes(command);
			_clientSocket.Client.SendBytes(bytes);
			_lastSend = DateTime.UtcNow;
		}

		public TcpCommonMessage SendReceive(TcpCommonMessage message, bool isAuth = false) =>
			SendReceive(message, null);

		internal TcpCommonMessage SendReceive(TcpCommonMessage message, TcpReadBuffer destination)
		{
			lock (_sync)
			{
				try
				{
					Send(message);
					return GetMessage(message.RequestId, 10000, destination);
				}
				catch
				{
					Disconnect();
					throw;
				}
			}

		}
		public byte[] Receive(int timeout = 10000)
		{
			var client = _clientSocket;
			if (client == null || timeout <= 0 ||
				!client.Client.Poll((int)Math.Min(int.MaxValue, timeout * 1000L), SelectMode.SelectRead))
				throw new TimeoutException();
			var available = client.Available;
			if (available == 0)
				throw new EndOfStreamException("TCP connection closed");

			var buffer = new byte[available];
			var size = client.Client.Receive(buffer);
			// Receive может прочитать меньше, чем Available: раньше хвост из нулей попадал в разбор ответа
			if (size < buffer.Length)
				Array.Resize(ref buffer, size);
			return buffer;
		}


		private void Disconnect()
		{
			_isAuth = false;
			_ping?.Dispose();
			_ping = null;
			_clientSocket?.Dispose();
			_clientSocket = null;
		}

		public void Stop()
		{
			lock (_sync)
			{
				_stopped = true;
				Disconnect();
			}
		}

		public void Dispose()
		{
			Stop();
		}
	}
}
