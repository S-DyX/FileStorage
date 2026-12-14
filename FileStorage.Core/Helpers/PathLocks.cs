using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Helpers
{
	// Logical operations cover both representations of a file and its journal event.
	// Physical operations also protect direct users of FileStorageVirtual. Lock order:
	// upload session -> logical paths -> physical paths -> short index update.
	internal sealed class PathLocks
	{
		private static readonly StringComparer Paths = OperatingSystem.IsWindows()
			? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		internal static readonly PathLocks Uploads = new();
		internal static readonly PathLocks Logical = new();
		internal static readonly PathLocks Physical = new();

		// Shards only guard registration. Unrelated paths never share a semaphore.
		private readonly Shard[] _shards = new Shard[64];

		private PathLocks()
		{
			for (int i = 0; i < _shards.Length; i++) _shards[i] = new Shard();
		}

		internal sealed class Shard
		{
			internal readonly Dictionary<string, Gate> Active = new(Paths);
			internal Gate Spare;
		}

		internal sealed class Gate : IDisposable
		{
			internal readonly SemaphoreSlim Semaphore = new(1, 1);
			private readonly Shard _owner;
			internal string Path;
			internal int References;

			internal Gate(Shard owner) => _owner = owner;

			internal void DropReference()
			{
				lock (_owner)
				{
					if (--References != 0) return;
					_owner.Active.Remove(Path);
					Path = null;
					_owner.Spare ??= this;
				}
			}

			public void Dispose()
			{
				Semaphore.Release();
				DropReference();
			}
		}

		private Gate Register(string path)
		{
			var shard = _shards[Paths.GetHashCode(path) & (_shards.Length - 1)];
			lock (shard)
			{
				if (!shard.Active.TryGetValue(path, out var gate))
				{
					gate = shard.Spare ?? new Gate(shard);
					shard.Spare = null;
					gate.Path = path;
					shard.Active.Add(path, gate);
				}
				// Include waiters so cancellation cannot detach a gate in use.
				gate.References++;
				return gate;
			}
		}

		internal Gate Enter(string path) => Wait(Path.GetFullPath(path));

		private Gate Wait(string fullPath)
		{
			var gate = Register(fullPath);
			try { gate.Semaphore.Wait(); return gate; }
			catch { gate.DropReference(); throw; }
		}

		internal async ValueTask<Gate> EnterAsync(string path, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			var gate = Register(Path.GetFullPath(path));
			try
			{
				await gate.Semaphore.WaitAsync(token).ConfigureAwait(false);
				return gate;
			}
			catch { gate.DropReference(); throw; }
		}

		internal readonly struct Pair : IDisposable
		{
			private readonly Gate _first, _second;
			internal Pair(Gate first, Gate second) => (_first, _second) = (first, second);
			public void Dispose()
			{
				_second?.Dispose();
				_first.Dispose();
			}
		}

		internal Pair EnterBoth(string source, string destination)
		{
			var a = Path.GetFullPath(source);
			var b = Path.GetFullPath(destination);
			int order = Paths.Compare(a, b);
			if (order > 0) (a, b) = (b, a);
			var first = Wait(a);
			try { return new Pair(first, order == 0 ? null : Wait(b)); }
			catch { first.Dispose(); throw; }
		}
	}
}
