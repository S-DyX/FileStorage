using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Interfaces
{
	internal static class LogMaintenance
	{
		private static readonly HashSet<FileStorageLog> Logs = new();
		private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
		private static Timer _timer;
		private static int _running;

		internal static void Register(FileStorageLog log)
		{
			lock (Logs)
			{
				if (_timer == null)
				{
					// Таймер живёт дольше запроса, который открыл первое хранилище.
					if (ExecutionContext.IsFlowSuppressed())
						_timer = new Timer(Tick, null, Interval, Interval);
					else
						using (ExecutionContext.SuppressFlow())
							_timer = new Timer(Tick, null, Interval, Interval);
				}
				Logs.Add(log);
			}
		}

		internal static void Unregister(FileStorageLog log)
		{
			lock (Logs)
			{
				if (Logs.Remove(log) && Logs.Count == 0)
				{
					_timer.Dispose();
					_timer = null;
				}
			}
		}

		private static void Tick(object state)
		{
			if (Interlocked.Exchange(ref _running, 1) != 0)
				return;
			try
			{
				FileStorageLog[] snapshot;
				lock (Logs)
					snapshot = Logs.ToArray();

				// Регистрация и закрытие других журналов не ждут дисковых операций.
				Parallel.ForEach(snapshot, new ParallelOptions { MaxDegreeOfParallelism = 4 }, log =>
				{
					try { log.Maintain(); }
					catch (Exception ex) { Trace.TraceError($"Log maintenance failed: {ex}"); }
				});
			}
			finally
			{
				Volatile.Write(ref _running, 0);
			}
		}
	}
}
