using FileStorage.Core.Interfaces;
using System.Buffers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Impl.Connections
{

	public enum TcpClientTypes
	{
		ReadFile = 0,
		WriteFile
	}

	public delegate void ReceiveMessage(byte[] message);

	public interface IUidObject
	{
		string Uid { get; }

		string StorageName { get; }

	}
	public delegate void StopHandler(TcpClientContainerBase item);

	public interface IWebSocketContainer
	{
		event StopHandler StopEvent;


		bool CanCall { get; }

		int CallPerSecond { get; set; }


		int Increment();

		int Decrement();

		void Stop();

		bool Broadcast<T>(T message);

		bool Broadcast(byte[] bytes);

		/// <summary>
		/// Адрес клиента для журнала; null, если соединение уже закрыто
		/// </summary>
		string RemoteEndPoint { get; }
	}

	public abstract class TcpClientContainerBase : IWebSocketContainer
	{
		public TcpClientContainerBase(TcpClientTypes clientType)
		{
			ClientType = clientType;
			CallPerSecond = 24;
		}

		public int Count;
		public int Seconds;
		public int CallPerSecond { get; set; }
		public IUidObject User { get; set; }
		public bool CanCall => CurrentCallPerSeconds <= CallPerSecond;
		public int CurrentCallPerSeconds;
		public DateTime LastSent;
		public ClientInfo ClientInfo { get; set; }
		public TcpClientTypes ClientType { get; }

		public event StopHandler StopEvent;
		public IUidObject Obj { get; protected set; }
		public TcpClient Client { get; protected set; }

		public string RemoteEndPoint
		{
			get
			{
				try
				{
					return Client?.Client?.RemoteEndPoint?.ToString();
				}
				catch (ObjectDisposedException)
				{
					return null;
				}
			}
		}

		private readonly object _sync = new object();
		public int Increment()
		{
			lock (_sync)
			{
				LastSent = DateTime.UtcNow;
				CurrentCallPerSeconds++;
				return Interlocked.Increment(ref Count);
			}

		}
		public bool Broadcast<T>(T message)
		{
			// JSON пишется сразу в кадр: без строки, её UTF-8 копии и копий в AddHeader.
			// Раньше ответ с файлом занимал в памяти 6–8 размеров файла, теперь — около двух.
			using (var frame = SocketExt.SerializeFrame(message, EstimateFrameSize(message)))
			{
				return SendFrame(Client, frame.GetBuffer(), (int)frame.Length);
			}
		}

		internal static int EstimateFrameSize<T>(T message)
		{
			// base64 увеличивает данные в 4/3 раза; запас — под остальные поля
			var common = (object)message as TcpCommonMessage;
			var content = common?.ReadCommand?.Content ?? common?.WriteCommand?.Content;
			return content == null ? 512 : (int)Math.Min(int.MaxValue / 2, content.LongLength * 4 / 3 + 1024);
		}

		private static bool SendFrame(TcpClient client, byte[] frame, int length)
		{
			if (client == null || !client.Connected)
				return false;
			var broadcastStream = client.GetStream();
			broadcastStream.Write(frame, 0, length);
			broadcastStream.Flush();
			return true;
		}
		public virtual bool Broadcast(byte[] bytes)
		{
			return Send(Client, bytes);
		}
		private static bool Send(TcpClient clientClient, byte[] message)
		{
			if (message == null)
				return false;
			var frame = message.AddHeader();
			return SendFrame(clientClient, frame, frame.Length);
		}
		public int Decrement()
		{
			lock (_sync)
			{
				CurrentCallPerSeconds--;
				return Interlocked.Decrement(ref Count);
			}
		}

		public abstract void Start();

		public virtual void Stop()
		{
			StopEvent?.Invoke(this);
		}
	}

	public class TcpClientContainer : TcpClientContainerBase, IDisposable
	{

		private readonly ILocalLogger _localLogger;

		private readonly NetworkStream _stream;
		private readonly IMessageProcessingService _messageProcessingService;
		private int _state;
		private const int Running = 1;
		private const int Stopped = 2;

		public event ReceiveMessage ReceiveMessageEvent;

		internal Task Completion { get; private set; } = Task.CompletedTask;

		public TcpClientContainer(TcpClient client,
			IUidObject obj,
			NetworkStream stream,
			IMessageProcessingService messageProcessingService,
			ILocalLogger localLogger,
			TcpClientTypes clientType,
			int callPerSecond = 24)
			: base(clientType)
		{
			CallPerSecond = callPerSecond;
			_stream = stream;
			_messageProcessingService = messageProcessingService;
			_localLogger = localLogger;
			Obj = obj;
			Client = client;
		}

		public bool Connected => Client.Connected;


		public bool IsRun() => Volatile.Read(ref _state) == Running;

		public override void Start()
		{
			if (Interlocked.CompareExchange(ref _state, Running, 0) == 0)
				Completion = ProcessAsync();
		}

		private async Task ProcessAsync()
		{
			// Start вызывается под блокировкой реестра. Данные могут быть уже в сокете.
			await Task.Yield();
			var buffer = ArrayPool<byte>.Shared.Rent(8192);
			try
			{
				var reader = new TcpFrameReader();
				while (IsRun())
				{
					int received = await _stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
					if (received == 0 || !IsRun())
						break;

					if (_messageProcessingService is MessageProcessingService service)
					{
						var commands = reader.AppendRequests(buffer, received);
						foreach (var command in commands)
						{
							if (!IsRun())
								return;
							await ReplyAsync(service, command).ConfigureAwait(false);
						}
					}
					else
					{
						// Сторонние реализации сохраняют прежний контракт обработки пачки.
						var commands = reader.Append(buffer, received);
						if (commands.Count == 0)
							continue;
						var response = _messageProcessingService.Process(commands, this);
						if (response?.Bytes != null)
							await _stream.WriteAsync(response.Bytes.AddHeader()).ConfigureAwait(false);
					}
				}
			}
			catch (Exception ex)
			{
				if (IsRun())
					_localLogger?.Error($"TCP {RemoteEndPoint}: {ex.Message}", ex);
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
				Stop();
			}
		}

		private async ValueTask ReplyAsync(MessageProcessingService service, (string Json, byte[] Content) command)
		{
			var reply = service.ProcessCommand(command, this, out var content, out var count);
			using var input = content;
			if (reply == null)
				return;
			if (count > 0)
			{
				await TcpReadFrame.WriteAsync(_stream, reply, input, count).ConfigureAwait(false);
				return;
			}
			using var frame = SocketExt.SerializeFrame(reply, EstimateFrameSize(reply));
			await _stream.WriteAsync(frame.GetBuffer().AsMemory(0, (int)frame.Length)).ConfigureAwait(false);
		}

		public override void Stop()
		{
			if (Interlocked.Exchange(ref _state, Stopped) == Stopped)
				return;
			try
			{
				// Закрытие сокета прерывает и ReadAsync, и ожидающую запись.
				_stream?.Dispose();
				Client?.Dispose();
			}
			finally
			{
				base.Stop();
			}
		}

		public override bool Broadcast(byte[] message)
		{
			try
			{
				return base.Broadcast(message);
			}
			catch (ObjectDisposedException e)
			{
				Stop();
				_localLogger?.Error(e.Message, e);
				return false;
			}
		}
		public bool Send(byte[] message)
		{
			var clientClient = Client;
			if (clientClient == null || !clientClient.Connected)
				return false;
			try
			{
				// '{' '@' + время (Int64) + длина (Int32) + данные + '#' — один массив вместо List<byte> и ToArray
				var array = new byte[message.Length + 15];
				array[0] = 123;
				array[1] = (byte)'@';
				BitConverter.TryWriteBytes(new Span<byte>(array, 2, 8), DateTime.UtcNow.Ticks);
				BitConverter.TryWriteBytes(new Span<byte>(array, 10, 4), message.Length);
				Buffer.BlockCopy(message, 0, array, 14, message.Length);
				array[array.Length - 1] = (byte)'#';

				var broadcastStream = clientClient.GetStream();
				broadcastStream.Write(array, 0, array.Length);
				broadcastStream.Flush();

			}
			catch (SocketException se)
			{
				if (se.ErrorCode == 10054 || se.ErrorCode == 10053)
				{
					Stop();
					_localLogger?.Error(se.Message, se);
					return false;
				}
			}
			catch (ObjectDisposedException e)
			{
				Stop();
				_localLogger?.Error(e.Message, e);
				return false;
			}
			return true;
		}
		public bool JustSend(byte[] message)
		{
			var broadcastStream = Client.GetStream();
			broadcastStream.Write(message, 0, message.Length);
			broadcastStream.Flush();
			return true;
		}

		public long? Ping(byte[] message)
		{
			if (Client == null)
				return null;
			long? timestamp = null;

			if (message != null)
			{
				try
				{
					var sw = new Stopwatch();
					sw.Start();
					Broadcast(message);
					sw.Stop();
					timestamp = sw.ElapsedMilliseconds;
				}
				catch (Exception ex)
				{
					_localLogger.Error(ex.Message, ex);
				}

			}

			return timestamp;

		}
		public void Dispose()
		{
			Stop();

		}
	}
}
