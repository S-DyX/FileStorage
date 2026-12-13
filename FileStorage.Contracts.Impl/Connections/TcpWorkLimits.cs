using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace FileStorage.Contracts.Impl.Connections
{
	// Лимиты общие для всех соединений одного обработчика, включая рукопожатия.
	internal sealed class TcpWorkLimits
	{
		private static readonly ConditionalWeakTable<IMessageProcessingService, TcpWorkLimits> Instances = new();

		internal static TcpWorkLimits For(IMessageProcessingService processor) =>
			Instances.GetValue(processor, static _ => new TcpWorkLimits());

		internal readonly SemaphoreSlim LargeFrames = Gate("TcpLargeFrames", 8);
		internal readonly SemaphoreSlim Operations = Gate("TcpHeavyOperations", 16);
		internal readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(Setting("TcpTransferTimeoutSeconds", 60, 86400));
		internal readonly TimeSpan UploadIdle = TimeSpan.FromSeconds(Setting("TcpUploadIdleSeconds", 1800, 86400));

		private static SemaphoreSlim Gate(string name, int fallback)
		{
			int count = Setting(name, fallback, 1024);
			return new SemaphoreSlim(count, count);
		}

		private static int Setting(string name, int fallback, int max) =>
			int.TryParse(Environment.GetEnvironmentVariable("FILESTORAGE_" + name), out int n) &&
			n > 0 && n <= max ? n : fallback;
	}
}
