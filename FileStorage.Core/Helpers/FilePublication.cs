using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FileStorage.Core.Helpers
{
    // One publication order for plain and folder storage. Only the rename may be retried.
    internal static class FilePublication
    {
        // An unrelated deletion may prune the directory after GetFullFileName.
        // Retry only opening, never a partial write.
        internal static FileStream OpenOutput(string path, bool append, bool asyncIO)
        {
            FileStream Open() => new(path, append ? FileMode.Append : FileMode.CreateNew, FileAccess.Write,
                append ? FileShare.ReadWrite | FileShare.Delete : FileShare.None, append && asyncIO ? 1 : 4096,
                asyncIO ? FileOptions.Asynchronous | FileOptions.SequentialScan : FileOptions.None);
            try { return Open(); }
            catch (DirectoryNotFoundException)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                return Open();
            }
        }

        internal static long SaveStream(IFileStorageVirtual files, IFileStorageLog log, FileCompressionSettings compression,
            ILocalLogger logger, Stream input, string path, string folder)
        {
            // Do not hold a path lock while invoking a caller-provided stream.
            using var guard = input.GetType() == typeof(MemoryStream) ? PathLocks.Logical.Enter(path) : null;
            // With asyncIO disabled both comparison and publication complete synchronously.
            var comparison = RepeatWrite.CheckAsync(files, path, input, false, default).GetAwaiter().GetResult();
            if (comparison.Same) return comparison.Length;

            var temp = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using var writer = files is FileStorageVirtual ? WindowsRename.TryOpenWriter(temp, asyncIO: false) : null;
                long length;
                using (var fallback = writer == null ? OpenOutput(temp, append: false, asyncIO: false) : null)
                {
                    var output = writer ?? fallback;
                    StreamHelper.CopyStream(input, output);
                    length = output.Length;
                }
                using var commit = guard == null ? PathLocks.Logical.Enter(path) : null;
                PublishAsync(files, log, compression, logger, path, temp, Path.GetFileName(path), folder,
                    false, null, default, writer, comparison.Compared).GetAwaiter().GetResult();
                return length;
            }
            catch
            {
                if (files.Exists(temp)) files.Delete(temp);
                FileArchive.TryDelete(temp + FileArchive.Extension + ".tmp");
                throw;
            }
        }

        // Only a new temporary in the destination directory is eligible. Keep streams,
        // hash-addressed writes and compression on their original staging paths.
        internal static async ValueTask<bool> TrySaveArrayAsync(IFileStorageVirtual files, IFileStorageLog log,
            FileCompressionSettings compression, ILocalLogger logger, string path, string folder,
            byte[] data, CancellationToken token)
        {
            if (!WindowsRename.Eligible(files, compression, data.Length,
                FileSignatureDetector.PrefixExtension(data, true))) return false;
            using var guard = await PathLocks.Logical.EnterAsync(path, token).ConfigureAwait(false);
            if (await AsyncDisk.SameBytesAsync(new FileInfo(path), data, token).ConfigureAwait(false))
            {
                files.Add(path);
                return true;
            }
            var temp = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
            var handle = WindowsRename.TryCreate(temp, path);
            if (handle == null) return false;
            try
            {
                using (handle)
                {
                    await RandomAccess.WriteAsync(handle, data, 0, token).ConfigureAwait(false);
                    var prepared = new AsyncDisk.PreparedFile(data.Length, false, false, handle);
                    await PublishAsync(files, log, compression, logger, path, temp, Path.GetFileName(path),
                        folder, false, prepared, token).ConfigureAwait(false);
                }
                return true;
            }
            catch
            {
                FileArchive.TryDelete(temp);
                throw;
            }
        }

        internal static async ValueTask PublishAsync(IFileStorageVirtual files, IFileStorageLog log,
            FileCompressionSettings compression, ILocalLogger logger, string path, string temp, string id,
            string folder, bool contentAddressed, AsyncDisk.PreparedFile? prepared, CancellationToken token, FileStream writer = null, bool compared = false)
        {
            long length = prepared?.Length ?? writer?.Length ?? new FileInfo(temp).Length;
            var target = contentAddressed || (!compared && prepared?.Same != false) ? new FileInfo(path) : null;
            var archive = FileArchive.GetArchiveName(path);
            bool same = target?.Exists == true && target.Length == length &&
                (contentAddressed || prepared?.Same == true || StreamHelper.FilesAreEqual(path, temp));
            bool sameArchive = contentAddressed && !target.Exists && files.Exists(archive) &&
                FileArchive.GetLength(archive) == length;
            // The staged file must be closed before deletion, archive publication or a custom move.
            if (writer != null && (same || sameArchive ||
                files is not FileStorageVirtual || !WindowsRename.Supports(path)))
            {
                writer.Dispose();
                writer = null;
            }
            if (same || sameArchive)
            {
                files.Delete(temp);
                files.Add(same ? path : archive);
                return;
            }

            var zip = prepared?.Compressed == false ? null : temp + FileArchive.Extension + ".tmp";
            bool compressed = prepared?.Compressed ?? FileArchive.TryCompress(temp, zip, id, compression, logger, writer);
            if (compressed && writer != null)
            {
                writer.Dispose();
                writer = null;
            }
            var source = compressed ? zip : temp;
            var destination = compressed ? archive : path;
            // Synchronous saves have no prepared block and never enter an async wait.
            if (prepared.HasValue && files is FileStorageVirtual local)
                await local.MoveAsync(source, destination, prepared.Value.Handle, token, writer).ConfigureAwait(false);
            else if (writer != null && files is FileStorageVirtual sync)
                sync.MoveStaged(source, destination, writer);
            else
                files.Move(source, destination);

            // Once the rename succeeds, finish the index, archive transition and event even on cancellation.
            if (compressed)
            {
                if (files.Exists(path)) files.Delete(path);
                files.Delete(temp);
            }
            else if (files.Exists(archive)) files.Delete(archive);
            log.Write(EventType.FileSave, id, length, folder);
        }
    }
}