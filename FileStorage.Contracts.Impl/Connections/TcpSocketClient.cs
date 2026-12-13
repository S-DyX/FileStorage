using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Impl.Connections
{
	public sealed class TcpSocketHotelClient : IDisposable
	{
		private readonly string _host;
		private readonly ILocalLogger _localLogger;
		private TcpClient _clientSocket;
		private NetworkStream _stream;
		private readonly object _sync = new object();
		private CancellationTokenSource _lifetime;

		public TcpClient ClientSocket => _clientSocket;


		private readonly int _port;
		private readonly string _address;
		public TcpSocketHotelClient(IFileStorageSettings settings, ILocalLogger localLogger = null)
		{
			_port = 11581;
			_address = "127.0.0.1";
			var connectionTcp = settings?.Connection?.Tcp;
			if (connectionTcp != null)
			{
				_address = connectionTcp?.Address;
				_port = connectionTcp.Port;
			}

			_host = $"{_address}:{_port}";
			this._localLogger = localLogger;
		}


		public delegate void RobotMessage(TcpCommonMessage[] messages);
		public event RobotMessage EventRobotMessage;


		private volatile bool _isAuth;

		private readonly object _syncAuth = new object();
		public bool IsConnected
		{
			get
			{
				return _clientSocket?.Connected == true;
			}
		}

		public bool IsAuth
		{
			get
			{
				return _isAuth;
			}
		}
		public void Auth()
		{
			lock (_syncAuth)
			{
				if (_isAuth && IsConnected)
					return;
				Stop();
				var client = new TcpClient { ReceiveTimeout = 1000, SendTimeout = 1000 };
				try
				{
					using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
					using (deadline.Token.Register(client.Dispose))
					{
						client.Connect(IPAddress.Parse(_address), _port);
						var stream = client.GetStream();
						stream.SendBytes(GetBytes(GetRobotAuth()));
						var reader = new TcpFrameReader();
						var buffer = new byte[8192];
						List<string> commands;
						do
						{
							int n = stream.Read(buffer, 0, buffer.Length);
							if (n == 0) throw new EndOfStreamException();
							commands = reader.Append(buffer, n);
						} while (commands.Count == 0);
						var reply = JsonConvert.DeserializeObject<TcpCommonMessage>(commands[0]);
						if (reply?.Type is not (TcpMessageType.OpenConnection or TcpMessageType.Ok))
						{
							client.Dispose();
							if (reply != null) EventRobotMessage?.Invoke(new[] { reply });
							return;
						}
						deadline.CancelAfter(Timeout.Infinite);
						deadline.Token.ThrowIfCancellationRequested();
						var lifetime = new CancellationTokenSource();
						lock (_sync)
						{
							_clientSocket = client;
							_stream = stream;
							_lifetime = lifetime;
							_isAuth = true;
						}
						EventRobotMessage?.Invoke(new[] { reply });
						if (_clientSocket == client)
							_ = ReceiveAsync(client, stream, reader, buffer, commands, lifetime.Token);
					}
				}
				catch (Exception ex)
				{
					client.Dispose();
					Stop();
					_localLogger?.Error($"TCP connection failed: {_host}", ex);
				}
			}
		}

		private TcpCommonMessage GetRobotAuth()
		{
			var authMessage = new TcpCommonMessage()
			{
				Type = TcpMessageType.OpenConnection,
				UtcNow = DateTime.UtcNow,
			};
			authMessage.RequestId = Guid.NewGuid().ToString();
			return authMessage;
		}

		private Dictionary<TcpMessageType, TcpCommonMessage> _commands = new Dictionary<TcpMessageType, TcpCommonMessage>();

		private readonly object _syncCommands = new object();

		public void Send(TcpCommonMessage message, bool withAuth = true)
		{
			lock (_syncCommands)
			{
				_commands[message.Type] = message;
			}

			Thread.Sleep(200);
			byte[] bytes = null;
			lock (_syncCommands)
			{
				var data = _commands.Values.ToArray();
				if (data.Any())
				{
					bytes = GetBytes(data);
					_commands.Clear();
				}
			}

			if (bytes != null)
				Send(bytes, withAuth);
		}



		public byte[] GetBytes<TValue>(TValue data)
		{
			var text = JsonConvert.SerializeObject(data);
			return System.Text.Encoding.UTF8.GetBytes(text);
		}
		public void Send(byte[] outStream, bool withAuth = true)
		{
			if (withAuth)
				Auth();
			if (IsConnected)
				SendLocal(outStream);


		}
		private void SendLocal(byte[] bytes)
		{
			lock (_syncAuth)
			{
				try
				{
					lock (_sync) _stream?.SendBytes(bytes);
				}
				catch
				{
					Stop();
					throw;
				}
			}

		}
		private async Task ReceiveAsync(TcpClient client, NetworkStream stream, TcpFrameReader reader,
			byte[] buffer, List<string> commands, CancellationToken token)
		{
			await Task.Yield();
			try
			{
				var heartbeat = Task.Delay(500, token);
				int start = 1; // подтверждение уже обработано
				while (!token.IsCancellationRequested)
				{
					for (int i = start; i < commands.Count && !token.IsCancellationRequested; i++)
					{
						var json = commands[i].TrimStart();
						var messages = json.StartsWith("[")
							? JsonConvert.DeserializeObject<TcpCommonMessage[]>(json)
							: new[] { JsonConvert.DeserializeObject<TcpCommonMessage>(json) };
						if (messages != null) EventRobotMessage?.Invoke(messages);
					}
					start = 0;
					var read = stream.ReadAsync(buffer.AsMemory(), token).AsTask();
					while (!read.IsCompleted)
					{
						if (await Task.WhenAny(read, heartbeat).ConfigureAwait(false) == read || token.IsCancellationRequested)
							break;
						lock (_sync)
							if (_clientSocket == client) stream.SendBytes(new byte[] { 32 });
						heartbeat = Task.Delay(500, token);
					}
					int n = await read.ConfigureAwait(false);
					if (n == 0) break;
					commands = reader.Append(buffer, n);
				}
			}
			catch (Exception ex)
			{
				if (!token.IsCancellationRequested) _localLogger?.Error("TCP receive failed", ex);
			}
			finally
			{
				lock (_syncAuth)
					if (_clientSocket == client) Stop();
			}
		}

		public void Stop()
		{
			lock (_syncAuth)
			lock (_sync)
			{
				_isAuth = false;
				_lifetime?.Cancel();
				_lifetime?.Dispose();
				_lifetime = null;
				_clientSocket?.Dispose();
				_clientSocket = null;
				_stream = null;
			}
		}

		public void Dispose()
		{
			Stop();
		}
	}
}
