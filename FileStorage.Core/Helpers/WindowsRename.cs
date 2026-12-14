using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using FileStorage.Core.Interfaces.Settings;

namespace FileStorage.Core.Helpers
{
    internal static class WindowsRename
    {
        private const uint WriteAndDelete = 0x40000000 | 0x10000;
        private const int CreateNew = 1, OpenExisting = 3, Overlapped = 0x40000000, FileRenameInfo = 3;

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security,
            int creation, int flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] info, int size);

        internal static bool Eligible(IFileStorageVirtual files, FileCompressionSettings compression,
            int length, string extension) =>
            OperatingSystem.IsWindows() && files is FileStorageVirtual &&
            !AsyncDisk.MayCompress(compression, length, extension);

        internal static bool Supports(string path) => path.Length < 260 && LocalPath(path);

        private static bool LocalPath(string path) =>
            OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path) &&
            !path.StartsWith(@"\\", StringComparison.Ordinal) && Path.GetFullPath(path).Equals(path, StringComparison.Ordinal);

        // Only the last request may reopen an owned prefix. Never create or truncate it.
        internal static FileStream TryOpenWriter(string path, bool resume = false, bool asyncIO = true)
        {
            if (!LocalPath(path)) return null;
            if (resume && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            // Folder TCP session suffixes can take a normalized local temp name past MAX_PATH.
            var source = path.Length < 260 ? path : @"\\?\" + path;
            var handle = CreateFileW(source, WriteAndDelete, (int)FileShare.Read, IntPtr.Zero,
                resume ? OpenExisting : CreateNew, (asyncIO ? Overlapped : 0) | (int)FileOptions.SequentialScan, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }
            try { return new FileStream(handle, FileAccess.Write, 1, asyncIO); }
            catch { handle.Dispose(); throw; }
        }

        // Only use CREATE_NEW on a fresh temporary file. On failure FileStream handles
        // directory creation, sharing and permission errors through the regular path.
        internal static SafeFileHandle TryCreate(string path, string target)
        {
            if (!Supports(path) || !Supports(target)) return null;
            var handle = CreateFileW(path, WriteAndDelete, (int)FileShare.Read, IntPtr.Zero, CreateNew, Overlapped, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            return null;
        }

        // FILE_RENAME_INFO has a pointer-aligned RootDirectory followed by
        // a byte count and UTF-16 name. No POSIX flags or read-only override.
        internal static bool Rename(SafeFileHandle handle, string target)
        {
            int lengthOffset = 2 * IntPtr.Size;
            int nameOffset = lengthOffset + sizeof(int);
            int size = nameOffset + target.Length * sizeof(char) + sizeof(int);
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                buffer.AsSpan(0, size).Clear();
                buffer[0] = 1; // ReplaceIfExists
                var bytes = MemoryMarshal.AsBytes(target.AsSpan());
                bytes.CopyTo(buffer.AsSpan(nameOffset));
                BitConverter.TryWriteBytes(buffer.AsSpan(lengthOffset), bytes.Length);
                return SetFileInformationByHandle(handle, FileRenameInfo, buffer, size);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        internal static bool Retry(Exception error, int attempt) =>
            OperatingSystem.IsWindows() && attempt < 5 &&
            (error is IOException || error is UnauthorizedAccessException) &&
            error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) or unchecked((int)0x80070005);
    }
}