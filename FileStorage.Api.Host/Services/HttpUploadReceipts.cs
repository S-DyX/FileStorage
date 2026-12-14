using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Api.Host.Services
{
    public sealed partial class HttpUploadSessions
    {
        // Separate sectors, so concurrent single-block uploads never rewrite the same sector.
        // A torn intent fails the digest check. Publication always follows a durable write.
        private const int SlotSize = 4096;
        private const int SlotCount = 8192 + 4096;
        private const int DigestOffset = 80;
        private readonly Stack<int> _free = new();
        private int _nextSlot;
        private FileStream _receipts;

        private void OpenReceipts()
        {
            _receipts = new FileStream(Path.Combine(_directory, "receipts.v1"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.RandomAccess);
            _smallCommits = new CommitQueue(_receipts, _disk);
            if (_receipts.Length != 0) _receipts.Flush(true);
            if (_receipts.Length > SlotSize * SlotCount) throw new InvalidDataException("Invalid receipt file size");
            // Scan before Recover removes abandoned .part files. An intent without a move
            // must be invalidated before the corresponding part can be discarded.
            var buffer = new byte[SlotSize * 64];
            int slot = 0;
            while (_receipts.Position < _receipts.Length)
            {
                int filled = 0;
                while (filled < buffer.Length)
                {
                    int n = _receipts.Read(buffer, filled, buffer.Length - filled);
                    if (n == 0) break;
                    filled += n;
                }
                for (int i = 0; i < filled; i += SlotSize, slot++)
                {
                    if (filled - i < SlotSize || !RestoreSlot(slot, buffer.AsSpan(i, SlotSize))) _free.Push(slot);
                }
            }
            _nextSlot = slot;
        }

        private bool RestoreSlot(int slot, ReadOnlySpan<byte> record)
        {
            long ticks = BinaryPrimitives.ReadInt64LittleEndian(record.Slice(72));
            if (ticks <= DateTime.UtcNow.Ticks || ticks > DateTime.MaxValue.Ticks) return false;
            long length = BinaryPrimitives.ReadInt64LittleEndian(record.Slice(64));
            if (length <= 0 || length > 65536) return false;
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(record.Slice(0, DigestOffset), digest);
            if (!digest.SequenceEqual(record.Slice(DigestOffset, 32))) return false;
            string key = Convert.ToHexString(record.Slice(0, 32));
            if (File.Exists(Path.Combine(_directory, key + ".part")))
            {
                ClearSlot(slot);
                return false;
            }
            string hash = Convert.ToHexString(record.Slice(32, 32));
            var saved = new Checkpoint(length, 0, Chain("", hash), hash, hash, (int)length,
                true, true, new DateTime(ticks, DateTimeKind.Utc));
            _sessions.Add(key, new Session { Saved = saved, Slot = slot });
            return true;
        }

        private static void EncodeSlot(Span<byte> destination, string key, Checkpoint value)
        {
            destination.Clear();
            Convert.FromHexString(key).CopyTo(destination);
            Convert.FromHexString(value.FirstHash).CopyTo(destination.Slice(32));
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(64), value.Offset);
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(72), value.Expires.Ticks);
            SHA256.HashData(destination.Slice(0, DigestOffset), destination.Slice(DigestOffset, 32));
        }

        private async ValueTask SaveSlot(string key, Session state, Checkpoint value, CancellationToken token)
        {
            lock (_sessions)
            {
                if (_free.TryPop(out int free)) state.Slot = free;
                else
                {
                    if (_nextSlot >= SlotCount) throw new InvalidOperationException("Receipt capacity exceeded");
                    state.Slot = _nextSlot++;
                }
            }
            var buffer = ArrayPool<byte>.Shared.Rent(SlotSize);
            try
            {
                EncodeSlot(buffer.AsSpan(0, SlotSize), key, value);
                token.ThrowIfCancellationRequested();
                await _smallCommits.Commit(state.Slot * SlotSize, buffer);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        private void ClearSlot(int slot) => _smallCommits.Clear(slot * SlotSize, SlotSize);

        private void ReleaseSlot(Session state)
        {
            if (state.Slot < 0) return;
            if (state.Saved == null || state.Saved.Expires > DateTime.UtcNow) ClearSlot(state.Slot);
            lock (_sessions)
            {
                _free.Push(state.Slot);
                state.Slot = -1;
            }
        }

        private void CloseFiles()
        {
            if (_disposed) _disk.Dispose();
            _groups?.Dispose();
            _available.Clear();
            _oldest.Clear();
            _receipts?.Dispose();
            _lease?.Dispose();
            _free.Clear();
        }
    }
}
