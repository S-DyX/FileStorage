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

			// после переподключения недочитанные кадры прежнего соединения не нужны
			_frameReader.Clear();
			var bytes = authMessage.GetCommonMessage();
			_clientSocket.Client.SendBytes(bytes);
			// ждём ответ именно на рукопожатие
			GetMessage(authMessage.RequestId);
		}
		private DateTime _lastSend = DateTime.UtcNow;

		// кадры ответов, полученные частично, дочитываются при следующем Receive
		private readonly TcpFrameReader _frameReader = new TcpFrameReader();
		public TcpCommonMessage GetMessage(string requestId, int timeout = 10000)
		{
			// Читаем кадры, пока не придёт ответ именно на этот запрос. Раньше разбирался только первый кадр,
			// и кадр считался полным раньше времени: запоздавший ответ на прерванный запрос или неполный кадр
			// давали null вместо ответа.
			var deadline = DateTime.UtcNow.AddMilliseconds(timeout);
			while (true)
			{
				var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
				if (remaining <= 0)
					throw new TimeoutException();
				var bytes = Receive(remaining);
				foreach (var command in _frameReader.Append(bytes, bytes.Length))
				{
					var message = JsonConvert.DeserializeObject<TcpCommonMessage>(command);
					if (message != null && message.RequestId == requestId)
						return message;
				}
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
					_clientSocket.ReceiveBufferSize = 65536;
					_clientSocket.ReceiveTimeout = 700;
					_clientSocket.SendTimeout = 1000;
					_clientSocket.ConnectAsync(_ip, _port, timeout.Token).AsTask().GetAwaiter().GetResult();
				}
				catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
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

			Send(JsonConvert.SerializeObject(message));
			EventSentMessage?.Invoke(message);
		}

		public void Send(string command)
		{
			var bytes = System.Text.Encoding.UTF8.GetBytes(command);
			_clientSocket.Client.SendBytes(bytes);
			_lastSend = DateTime.UtcNow;
		}

		public TcpCommonMessage SendReceive(TcpCommonMessage message, bool isAuth = false)
		{
			lock (_sync)
			{
				try
				{
					Send(message);
					return GetMessage(message.RequestId);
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
			_frameReader.Clear();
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
