using FileStorage.Core.Interfaces;
using FileStorage.Core.Helpers;
using System.IO;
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
		private readonly CancellationTokenSource _stop = new();
		private readonly TcpWorkLimits _limits;
		private TcpUploads _uploads;
		internal TcpUploads Uploads => _uploads ??= new TcpUploads();

		private long _deadline = long.MaxValue;

		private void ArmDeadline(long? frameStart = null)
		{
			long now = Environment.TickCount64;
			long deadline = frameStart.HasValue ? frameStart.Value + (long)_limits.TransferTimeout.TotalMilliseconds : long.MaxValue;
			if (_uploads?.OldestUpdate is long last)
				deadline = Math.Min(deadline, last + (long)_limits.UploadIdle.TotalMilliseconds);
			if (deadline <= now)
				throw new TimeoutException("TCP transfer or unfinished upload timed out");
			if (_deadline != deadline)
			{
				_stop.CancelAfter(deadline == long.MaxValue ? Timeout.Infinite : (int)(deadline - now));
				_deadline = deadline;
			}
		}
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
			_limits = TcpWorkLimits.For(messageProcessingService);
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
			var service = _messageProcessingService as MessageProcessingService;
			bool reserved = false;
			long? frameStart = null;
			var reader = new TcpFrameReader { PoolWrites = service?.CanPoolWrites == true };
			try
			{
				while (IsRun())
				{
					if (reader.NeedsLargeBuffer && !reserved)
					{
						ArmDeadline(Environment.TickCount64);
						await _limits.LargeFrames.WaitAsync(_stop.Token).ConfigureAwait(false);
						reserved = true;
						frameStart = Environment.TickCount64;
					}
					ArmDeadline(frameStart);
					// Stop closes the socket. Only reads with an armed timer also need cancellation.
					var readToken = _deadline == long.MaxValue ? CancellationToken.None : _stop.Token;
					int received = await _stream.ReadAsync(reader.ReceiveBuffer(), readToken).ConfigureAwait(false);
					if (received == 0 || !IsRun() || _stop.IsCancellationRequested)
						break;

					if (service != null)
					{
						var commands = reader.ParseReceived(received);
						if (commands.Count > 0 && reserved)
							frameStart = Environment.TickCount64;
						foreach (var command in commands)
						{
							if (!IsRun() || _stop.IsCancellationRequested)
								return;
							if (!string.IsNullOrWhiteSpace(command.Json))
								await ReplyAsync(service, command).ConfigureAwait(false);
						}
					}
					else
					{
						// Сторонние реализации сохраняют прежний контракт обработки пачки.
						var commands = reader.ParseText(received);
						if (commands.Count != 0)
						{
							ArmDeadline(Environment.TickCount64);
							await _limits.Operations.WaitAsync(_stop.Token).ConfigureAwait(false);
							try
							{
								var response = _messageProcessingService.Process(commands, this);
								if (response?.Bytes != null)
									await _stream.WriteAsync(response.Bytes.AddHeader(), _stop.Token).ConfigureAwait(false);
							}
							finally { _limits.Operations.Release(); }
						}
					}
					reader.ReleasePayload();
					if (reserved && !reader.NeedsLargeBuffer)
					{
						_limits.LargeFrames.Release();
						reserved = false;
						frameStart = null;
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
				reader.ReleasePayload();
				reader.ReleaseBuffer();
				if (reserved)
					_limits.LargeFrames.Release();
				try { if (_uploads != null) await _uploads.AbortAsync(_localLogger).ConfigureAwait(false); }
				finally { Stop(); }
			}
		}

		private async ValueTask ReplyAsync(MessageProcessingService service, (string Json, byte[] Content, int Count) command)
		{
			ArmDeadline(Environment.TickCount64);
			var message = service.ParseCommand(command, out var reply);
			bool heavy = message?.Type is TcpMessageType.Read or TcpMessageType.Write or TcpMessageType.Move
				or TcpMessageType.Delete or TcpMessageType.GetCount;
			if (heavy)
				await _limits.Operations.WaitAsync(_stop.Token).ConfigureAwait(false);
			try
			{
				Stream content = null;
				int count = 0;
				if (message != null)
					(reply, content, count) = await service.ProcessCommandAsync(message, command.Content == null ? null : command.Count, this, _stop.Token).ConfigureAwait(false);
				await using var input = content;
				if (reply == null)
					return;
				ArmDeadline(Environment.TickCount64);
				if (count > 0)
					await TcpReadFrame.SendAsync(_stream, reply, input, count, _stop.Token).ConfigureAwait(false);
				else
				{
					using var frame = SocketExt.SerializeFrame(reply, EstimateFrameSize(reply));
					await _stream.WriteAsync(frame.GetBuffer().AsMemory(0, (int)frame.Length), _stop.Token).ConfigureAwait(false);
				}
			}
			finally
			{
				if (heavy)
					_limits.Operations.Release();
			}
		}

		public override void Stop()
		{
			if (Interlocked.Exchange(ref _state, Stopped) == Stopped)
				return;
			try
			{
				_stop.Cancel();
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
