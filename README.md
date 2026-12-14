# FileStorage

[Русская версия](https://github.com/S-DyX/FileStorage/blob/HEAD/README.ru.md)

Hierarchical file storage for .NET: files are addressed by id and stored on disk in a balanced tree of
folders (the leaves are files), so no directory grows to millions of entries. No database is needed:
the location of a file is computed from its id.

The repository contains the storage library, a ready-to-run server with HTTP and TCP APIs, and .NET clients.

| Component | What it is |
|---|---|
| [FileStorage.Core](https://www.nuget.org/packages/FileStorage.Core) | Storage library (NuGet) |
| FileStorage.Core.Async | Previous async version of the library (.NET 6) |
| FileStorage.Contracts.Impl | Server services: HTTP/TCP handlers, synchronization |
| FileStorage.Api.Host | Server: HTTP API (port 11580) and TCP command server (port 11581) |
| [FileStorage.Contracts.Rest.Impl](https://www.nuget.org/packages/FileStorage.Contracts.Rest.Impl) | .NET clients: REST and TCP |
| Install | deb and rpm packages with a systemd service |

## Building NuGet packages

Run `./pack.ps1` from the repository root in PowerShell with the .NET 10 SDK installed.
The script writes `FileStorage.Core` and `FileStorage.Contracts.Rest.Impl` to `artifacts/packages`.
Each package targets .NET 6, 8, 9 and 10. The script does not publish packages.
Run `dotnet test FileStorage.Tests` with the .NET 6 runtime installed to run the regression tests.

## Named storage cache

Each factory keeps up to 128 active storages. Set `FILESTORAGE_StorageCacheCapacity`
to a positive integer before startup to change the limit. The factory evicts the
storage least recently accessed through `Get` or `Create`, flushing pending events
and releasing its journal index. Existing references remain usable. Writes through
an evicted reference flush immediately until the factory reopens it. Use `GetNames()`
to list all known names. Calling `GetAll()` opens every storage.

The first history query indexes journal files and pending events. Ordinary writes
skip loading history. A shared timer flushes events every minute and releases indexes
after five minutes without a history query. The queue also flushes at 4096 events.
Unloading is deferred during `ClearTtl` and `GetIds`. The storage count limit leaves
the size of each active index unrestricted.

## Features

- **Two kinds of storages.** *File storage* — a file per id. *Folder storage* — files grouped by a folder
  id (e.g. all attachments of a document), with move between folders.
- **Named storages.** One server hosts several independent storages; select one with the `name` parameter.
- **External ids.** Your own ids are mapped to internal ids (SHA-1), so any string can be a file key.
- **Chunked upload and partial reads.** Upload in chunks with sessions, read by offset, HTTP Range requests.
- **Transparent compression.** Files of well compressible types (text, csv, json, xml, doc/xls, bmp, wav…)
  are stored as `<id>.zip` and unpacked on read. On by default, no configuration needed.
- **Content type detection** by file signature (magic bytes) for downloads.
- **Change log** for synchronization and **TTL cleanup** of old files.
- **Content addressing.** `SaveAsHash` stores a file under the hash of its content (deduplication).

## How files are stored

The internal id (usually SHA-1 of your id) defines the path. With `TreeDepth = 3` and `ElementsCount = 6`
the id `a1b2c3d4…` is stored as:

```
<RootDirectory>/<storage name>/a/1/b/2c3/a1b2c3d4…        (or a1b2c3d4….zip when compressed)
```

A file is either `<id>` or `<id>.zip`; if neither exists, there is no such file. `TreeDepth` and
`ElementsCount` define the layout on disk: change them only for a new, empty storage
(for an existing one use the `changeDepth` API).

## Quick start

### Docker

```bash
docker run -d --name filestorage \
  -p 11580:11580 -p 11581:11581 \
  -v filestorage-data:/var/bsa/filestorage \
  bsacore/filestorageapihost
curl http://localhost:11580/api/v1/version
```

### Linux packages (deb, rpm)

```bash
sudo apt install ./bsa-filestorage_<version>_amd64.deb      # Debian, Ubuntu, Astra Linux
sudo dnf install ./bsa-filestorage-<version>-1.x86_64.rpm   # RHEL, Rocky, Alma, Fedora, RED OS
systemctl status bsa-filestorage
```

Building the packages and the file layout: [Install/README.md](https://github.com/S-DyX/FileStorage/blob/HEAD/Install/README.md) (in Russian).

### From source

```bash
dotnet run --project FileStorage.Api.Host
```

## Configuration

`filestorage.json` next to the server (or `/etc/bsa-filestorage/filestorage.json` for the packages):

```json
{
  "RootDirectory": "/var/bsa/filestorage",
  "ElementsCount": 6,
  "TreeDepth": 3,
  "Connection": { "Tcp": { "Address": "127.0.0.1", "Port": 11581 } }
}
```

Any key can be overridden by an environment variable with the `FILESTORAGE_` prefix
(`__` separates nested keys), e.g. `FILESTORAGE_Connection__Tcp__Address=0.0.0.0`.
The HTTP address is set in `appsettings.json`: `FileStorage:Host` (default `http://localhost:11580`),
or the `FileStorage__Host` environment variable.

### Asynchronous TCP client

Use `AsyncTcpStorageClient` from `FileStorage.Contracts.Rest.Impl` 9.0.41 or later.
Reuse one client across requests. Pass internal IDs, including the optional `folderId`.
Use `GetSha1Hash()` once for an external ID.

```csharp
using FileStorage.Contracts.Rest.Impl.FileStorage;
using Service.Registry.Common.Entities;

var endpoint = new TcpClientResponseSettings { Address = "127.0.0.1", Port = 11581 };
await using var client = await AsyncTcpStorageClient.ConnectAsync(endpoint, maxConnections: 4);
var id = "invoice-42".GetSha1Hash();
await using var input = File.OpenRead("invoice.pdf");
await client.SaveBytesAsync(id, input, "docs");
var size = client.GetSizeAsync(id, "docs");
var header = client.GetBytesAsync(id, 0, 8, "docs");
await Task.WhenAll(size, header);
await using var output = File.Create("copy.pdf");
await client.WriteToStreamAsync(id, output, "docs");
```

The client opens one connection initially, up to four by default. Each operation leases
one connection until completion. Excess callers await a free slot with cancellation.
The handshake has a 10-second deadline and each network command has a 60-second deadline.
A cancelled or failed transfer discards its socket. A lost acknowledgement can mean the
server already committed a write, so the client never retries automatically. A download
may leave a partial output. Caller streams stay open and should honor cancellation.
Dispose the client with `await using` to cancel and drain outstanding operations.
The existing synchronous services still serialize requests on their own sockets.

### TCP limits

Set these environment variables before startup. Connections using the same command processor share the limits.

| Variable | Default | Purpose |
| --- | ---: | --- |
| `FILESTORAGE_TcpLargeFrames` | 8 | Concurrent frames larger than 8 KiB |
| `FILESTORAGE_TcpHeavyOperations` | 16 | Concurrent Read, Write, Move, Delete and GetCount operations |
| `FILESTORAGE_TcpTransferTimeoutSeconds` | 60 | Timeout in seconds applied separately to waiting for a slot, receiving a large frame and sending a response |
| `FILESTORAGE_TcpUploadIdleSeconds` | 1800 | Maximum idle time in seconds between chunks of each unfinished upload |

Valid limits range from 1 to 1024 and timeouts from 1 to 86400. Invalid values use the defaults.
These settings control concurrency. Total process memory also depends on command sizes and connection count.

After OpenConnection, send all chunks of an upload on the same connection. Each connection supports up to
32 unfinished uploads. If any one exceeds its idle timeout, the server closes the connection.
For new multipart uploads starting with at least 64 KiB, the server can keep one temporary file open
per connection between chunks, up to 16 per process. Other uploads reopen the file for each chunk.
On disconnect the server removes unfinished parts created by that connection. It checks the size and
write time first unless an open handle on Windows already prevents writes and deletion.
After a disconnect, restart the upload with a new SessionId.

The built-in TCP handlers use asynchronous disk I/O for Read and Write, including comparison,
compression and cache population. Upload buffers are reused even for partial blocks. Only the
decoded bytes are written. When comparing staged files of at least 1 MiB, the server checks
the tail and midpoint for differences before scanning all bytes. A match always requires a
full comparison before skipping a replacement. Both files are read concurrently into separate
parts of the same buffer. Each idle connection keeps a 512-byte managed frame buffer.
The server uses the operating system's default TCP receive buffer. Frames above
8 KiB require a large-frame slot before expansion. File opens, metadata and renames remain
synchronous. Custom services keep their existing contracts.

When downloading to a stream, the TCP client requests the first 1 MiB range directly. The
built-in server fills the range up to EOF. A short first range completes the transfer without
a size request. For a full first range the client requests the size to bound further reads.
Legacy whole-file replies remain supported.

### Compression (optional)

Compression is enabled with the defaults below; the `Compression` section overrides only the keys it contains.

```json
"Compression": {
  "Enabled": true,          // compress new files; existing archives are read anyway
  "MinSize": 4096,          // bytes
  "MaxSize": 268435456,     // bytes
  "MaxRatio": 0.9,          // keep the archive only if it is not larger than 90% of the file
  "Level": "Optimal",       // Optimal, Fastest, SmallestSize
  "CompressUnknown": false, // compress files of an unknown type
  "Extensions": ["txt", "csv", "json", "xml", "html", "svg", "rtf", "ps", "doc", "xls", "ppt", "msg",
                 "bmp", "tif", "ico", "psd", "wav", "tar", "sqlite", "exe", "wasm", "ttf", "otf"]
}
```

Archives larger than 1 MB are unpacked on read into a temporary folder and kept there for 5 minutes
after the last read, so partial reads do not unpack the archive again.

## HTTP API

Base paths: `/api/v1/fileStorage` and `/api/v1/folderStorage`. Every method accepts `name=<storage>`.
Folder storage methods take `folderId` and `fileId` instead of `id`.

| Method | Path | Purpose |
|---|---|---|
| `POST` | `upload` | multipart upload; the file name is the external id (file storage) |
| `POST` | `upload-block` | binary block with SHA-256 and offset acknowledgement |
| `POST` | `savebytes` | write a chunk: `{ id, folderId, bytes, sessionId, close }` |
| `GET` | `stream?id=` | download, supports `Range` |
| `GET` | `stream/external?id=` | download by external id |
| `GET` | `getbytes?id=&offset=&count=` | read a part of a file |
| `GET` | `exists?id=`, `exists/External?id=` | does the file exist |
| `GET` | `size?id=` | file size |
| `GET` | `external?id=` | internal id for an external id |
| `GET` | `delete?id=`, `delete/external?id=` | delete |
| `GET` | `move?folderId=&toFolderId=&fileId=` | move a file to another folder (folder storage) |
| `GET` | `clearTtl?daysAgo=` | delete files older than N days (folder storage) |
| `GET` | `count`, `list` | number of files, names of storages |
| `GET` | `path?id=` | full path on the server disk |
| `GET` | `changeDepth?newDepth=` | change the tree depth of a storage |
| `GET` | `/api/v1/version` | server version |

The API has no authentication: expose ports 11580 and 11581 only to trusted networks.

## .NET clients

```bash
dotnet add package FileStorage.Contracts.Rest.Impl
```

```csharp
var settings = new RestClientResponseSettings { Host = "http://localhost:11580/" };
IFileStorageRestService files = new FileStorageRestService(settings);

using (var input = File.OpenRead("report.csv"))
{
    var id = files.Upload("report-2026.csv", input, "reports");   // one multipart request
}

using (var stream = files.OpenReadByExternalId("report-2026.csv", "reports"))
using (var output = File.Create("copy.csv"))
{
    stream.CopyTo(output);
}

IFolderStorageRestService folders = new FolderStorageRestService(settings);
folders.Write("document-42", "scan.pdf", "attachments", File.ReadAllBytes("scan.pdf"), null);
var size = folders.GetSize("document-42", "scan.pdf", "attachments");
```

For partial reads, `FileStorageRestService.GetBytes` and the offset overload of
`FolderStorageRestService.Read` send one GET to `stream` with a byte range.
The client checks HTTP 206 and reads binary data directly into the result array.
A read past EOF returns an empty array. A missing file returns `null`.
If the server ignores Range (200) or returns 404 or 405, the client tries the
legacy JSON/Base64 `getbytes` route once within the same timeout.

Full downloads use one GET to `stream`. On HTTP 404 or 405 the client checks the size and
uses the legacy `getbytes` route if the file exists. The concrete REST clients support
asynchronous downloads with cancellation.

```csharp
var httpFiles = new FileStorageRestService(settings);
var httpFolders = new FolderStorageRestService(settings);
await httpFiles.WriteToStreamAsync(internalId, "reports", output, token);
await httpFolders.ReadAsync("document-42", "scan.pdf", "attachments", scanOutput, token);
```

HttpClient.Timeout covers the entire copy. Cancellation can leave partial data in the
destination stream, which remains open. For manual reads use `OpenReadAsync` and dispose
the returned stream after use.

### Resumable HTTP uploads

The SaveBytes and Write stream overloads send up to 16 MiB in one POST. Larger files
and non-seekable streams use 8 MiB blocks. Generate and persist a unique session ID for each new stream upload.

With client 9.0.45 and server 6.0.23 or later, nonempty byte arrays up to 16 MiB
use one binary POST to `save-binary` with SHA-256 verification. The server closes
the specified append session just like `savebytes`. The client falls back to JSON
on 404 or 405. It never automatically repeats a write after a timeout or server
error. Empty arrays keep using JSON.

Client 9.0.46 and server 6.0.24 also support a single binary POST to
`save-binary-large` above 16 MiB. The same fallback rules apply. Starting at
1 MiB the server streams the request to a temporary file with a 512 KiB buffer,
verifies SHA-256 and publishes the file. Temporary disk quotas apply. The caller
still holds the entire array. Check reverse proxy size and timeout limits.
Use a stream for resumable uploads.

On Windows the built-in stores can publish uncompressed files through the open
write handle for async byte arrays, synchronous and asynchronous streams,
hash-based saves and multipart TCP and HTTP uploads. TCP retains up to 16
writers across blocks and can reopen an owned part for its last block.
HTTP closes intermediate blocks and keeps the final writer through checkpoint
and publication. A failed final append can be retried from the confirmed offset.
Archives and unsupported paths use the ordinary move path.
A temporary denial of access or sharing/lock violation during comparison open or
rename allows up to five retries per step (2, 4, 8, 16, 32 ms requested delays).
Async waits support cancellation before publication. Persistent errors propagate.
The operation never deletes the destination before replacement. Use one volume
for atomic rename. Journal flushing is separate from the rename.

The `FileStorage.Core.Publication` meter measures successful publication steps
in milliseconds. `file_move` measures file replacement including a directory retry,
`index_update` includes the index lock, and `journal_write` measures event submission.
`journal_batch` covers writing and closing a batch and can overlap submission.
An event can remain buffered until a later flush. Counters `handle_moves`,
`comparison_retries` and `rename_retries` track successful handle renames and retries.

Below 1 MiB the server verifies the exact request length in a pooled buffer.
If no prior block exists, it compares the bytes with the target before writing.
Set `FILESTORAGE_HttpUploadArrayParallel` to limit concurrent binary array uploads
(1–4, default 4). This covers body reads through publication on both binary routes.
The `FileStorage.Http.Upload` meter reports durations in milliseconds for
`queue`, `read`, `sha256`, `publication_wait`, `small_save`, `large_stage`,
`write_wait` and `large_publish`. Reads, hashing and write waits overlap
with large-file staging. Buffered stream blocks also contribute to read and hash metrics.

```csharp
var session = Guid.NewGuid().ToString("N");
await httpFiles.SaveBytesAsync(internalId, "reports", input, session, token);
await httpFolders.WriteAsync("document-42", "scan.pdf", "attachments", scanInput,
    Guid.NewGuid().ToString("N"), token);
```

To resume, reopen the same immutable input at the original position and repeat the
call with the same session ID and block sizes. The client resends block zero, verifies
the SHA-256 chain of the acknowledged prefix and skips its remaining blocks. A
non-seekable input needs temporary disk space for one block. Caller streams stay open.
Empty streams are skipped.

Server 6.0.21 and later store pending blocks and receipts in `RootDirectory/.fs-http-v1`.
Keep this directory on the same filesystem as the target files. A single server
process holds an exclusive writer lock for the root. Preserve the directory across
restarts. On first use of a recovered upload, the server verifies its SHA-256 chain.
The default retention period is 30 minutes from the last accepted block
(`FILESTORAGE_HttpUploadSessionSeconds`). Expired sessions and evicted completion
receipts cannot protect a later retry from starting a fresh upload.

`FILESTORAGE_HttpUploadTempBytes` sets the server-wide temporary payload budget in
bytes (default 137438953472, 128 GiB). It includes pending data, in-flight reservations
and estimated ZIP workspace. HTTP 507 means the block cannot fit. Increase the quota
or wait for space before resuming the same session. Small metadata files, filesystem
overhead, client buffers and published files are outside this budget. Uncompressed
publication moves the staged file directly. Compression can still create an archive.
An initial 404 or 405 selects the legacy savebytes route without retry or resume.

Starting with 6.0.22 the server stores receipts for single-block uploads up to
64 KiB in `receipts.v1` in the session directory. Keep it with the other session
files. The receipt file uses up to 48 MiB outside the payload budget. Version
6.0.21 cannot read this format. `FILESTORAGE_HttpUploadSmallParallel` limits
concurrent small upload staging writes (default 2, range 1–512). The overall
`FILESTORAGE_HttpUploadParallel` limit still applies. The server retries opening
a temporarily locked file. If contention persists, HTTP 503 allows the same
block to be retried with its original offset and session ID.

Server 6.0.28 groups durable metadata writes for concurrent HTTP sessions.
Keep `checkpoints.v1` with the session directory. It uses up to 96 MiB outside
the payload budget. Two checksummed pages per session protect the last accepted
prefix. The server waits for the group's disk flush before acknowledging a block.
Small receipts use a separate queue for `receipts.v1`. Existing JSON sessions
continue in their original format. By default, new sessions use the shared
checkpoint file when other requests are active. Set
`FILESTORAGE_HttpUploadGroupCommit=true` to select it even for a single upload,
or `false` to use JSON for new sessions. This switch does not change small receipts.
Older servers cannot restore grouped sessions. Finish them and allow receipts
to expire before downgrading. The `FileStorage.Http.Upload` meter reports
`group_records` and `group_flush` (duration in ms, one sample per group).

Server 6.0.29 collects HTTP body fragments into writes of up to 128 KiB.
Reading the next chunk can overlap one pending disk write.
At most eight requests per process use larger buffers. Further requests continue
with 64 KiB buffers. For streamed blocks the server verifies the hash, flushes
the data to disk, then saves the checkpoint. Small single-block receipts keep
their write-through path. `FILESTORAGE_HttpUploadFlushParallel` limits concurrent
data flushes per root (default 8, range 1–512). The `FileStorage.Http.Upload`
histograms `block_write`, `block_flush_wait` and `block_flush` measure individual
writes, queue time and disk flushes in ms. Write time is included in `block_copy`.

The built-in client allows 10 seconds for connection, 60 seconds without transfer
progress and 120 seconds for acknowledgement. The overall timeout is disabled by
default. Custom HttpClient and proxy limits also apply.

TCP clients (`TcpFileStorageService`, `TcpFolderStorageService`) implement the same interfaces over the
TCP command protocol. With [Service.Registry](https://www.nuget.org/packages/Service.Registry) the clients are
created by name: `new ServiceRegistryFactory().CreateRest<IFileStorageRestService>()`.

## Using the library directly

```bash
dotnet add package FileStorage.Core
```

```csharp
var settings = new FileStorageSettings("/data/storage");
using var factory = new FileStorageFactory(settings, new FileStorageVirtual(), null);
var storage = factory.Get("docs");

using (var input = File.OpenRead("contract.docx"))
{
    storage.Save(input, "contract-17");
}

if (storage.Exists("contract-17"))
{
    using var stream = storage.GetStream("contract-17");   // compressed files are unpacked transparently
}

using var photo = File.OpenRead("photo.jpg");
var token = storage.SaveAsHash(photo); // id = SHA-1 of the content
```

### Asynchronous file I/O

The concrete FileStorage and FolderStorage classes expose SaveAsync (stream or byte array),
SaveStreamAsync (returns FileToken), AppendAsync, ReadAsync and CopyToAsync. FileStorage also
provides SaveAsHashAsync and GetHashAsync. All accept a CancellationToken. The existing interfaces
remain unchanged. Use separate storage names when running these examples together.

```csharp
using var files = new FileStorage.Core.FileStorage("async-docs", settings, new FileStorageVirtual(), null);
using var folders = new FolderStorage("images", settings, new FileStorageVirtual(), null);
var info = new FolderStorageInfo { FolderId = new string('A', 40), FileId = new string('B', 40) };
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using var source = new FileStream("photo.jpg", FileMode.Open, FileAccess.Read,
    FileShare.Read, 65536, FileOptions.Asynchronous);
var saved = await files.SaveAsHashAsync(source, timeout.Token);
source.Position = 0;
await folders.SaveAsync(source, info, timeout.Token);
var header = new byte[128];
int read = await folders.ReadAsync(info, header, 0, timeout.Token);
await files.CopyToAsync(saved.StorageId, Stream.Null, timeout.Token);
```

Streams supplied by the caller stay open. ReadAsync fills the requested range up to EOF.
A missing file raises FileNotFoundException. Cancelling a staged save before publication leaves the
previous file intact. Cancelling a direct append can leave a partial addition. File opens, metadata,
renames and the journal commit are synchronous. Async archive reads decompress directly from ZIP.

Set FILESTORAGE_ArchiveCacheBytes before startup to limit the logical size of cached unpacked files
per process (default 1 GiB, zero disables disk caching). Synchronous GetStream reads entries above
1 MiB directly from ZIP if the cache cannot reserve enough space. Seeking backwards then restarts
decompression. Cached entries expire after five idle minutes.

## License

[BSD-2-Clause](https://github.com/S-DyX/FileStorage/blob/HEAD/LICENSE). Project page: http://bsasearch.ru/filestorage.html
