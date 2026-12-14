# FileStorage

[English version](README.md)

Иерархическое файловое хранилище для .NET: файлы адресуются по id и хранятся на диске в сбалансированном
дереве каталогов (листья — файлы), поэтому ни в одном каталоге не скапливаются миллионы файлов. База данных
не нужна: расположение файла вычисляется по его id.

В репозитории — библиотека хранилища, готовый сервер с HTTP- и TCP-API и клиенты для .NET.

| Компонент | Что это |
|---|---|
| [FileStorage.Core](https://www.nuget.org/packages/FileStorage.Core) | Библиотека хранилища (NuGet) |
| FileStorage.Core.Async | Предыдущая асинхронная версия библиотеки (.NET 6) |
| FileStorage.Contracts.Impl | Сервисы сервера: обработчики HTTP/TCP, синхронизация |
| FileStorage.Api.Host | Сервер: HTTP API (порт 11580) и TCP-сервер команд (порт 11581) |
| [FileStorage.Contracts.Rest.Impl](https://www.nuget.org/packages/FileStorage.Contracts.Rest.Impl) | Клиенты .NET: REST и TCP |
| Install | Пакеты deb и rpm со службой systemd |

## Сборка NuGet

Из корня репозитория запустите `./pack.ps1` в PowerShell с установленным SDK .NET 10.
В `artifacts/packages` появятся пакеты `FileStorage.Core` и `FileStorage.Contracts.Rest.Impl`.
Каждый содержит сборки для .NET 6, 8, 9 и 10. Скрипт не публикует пакеты.
Для запуска регрессионных тестов выполните `dotnet test FileStorage.Tests` с установленной средой выполнения .NET 6.

## Кеш именованных хранилищ

Каждая фабрика держит до 128 активных хранилищ. Перед запуском можно задать другой
положительный лимит через переменную окружения `FILESTORAGE_StorageCacheCapacity`.
При достижении лимита фабрика выбирает хранилище, к которому дольше всего не обращались
через `Get` или `Create`. Она сохраняет очередь событий и освобождает индекс журнала.
Ранее выданные ссылки остаются рабочими. До повторного открытия через фабрику запись
через такую ссылку сразу сохраняет события на диск. `GetNames()` сохраняет все известные
имена. Для получения списка имён используйте его, так как `GetAll()` открывает все объекты.

Первый запрос истории строит индекс из файлов журнала и несохранённых событий.
Обычная запись не загружает историю. Общий таймер раз в минуту сохраняет события
и освобождает индексы, к которым не обращались пять минут. Очередь также сбрасывается
при накоплении 4096 событий. Во время `ClearTtl` и `GetIds` выгрузка откладывается
до завершения операции. Лимит количества хранилищ не ограничивает размер активного индекса в байтах.

## Возможности

- **Два вида хранилищ.** *Файловое* — файл по id. *Папочное* — файлы сгруппированы по id папки
  (например, все вложения документа), есть перенос между папками.
- **Именованные хранилища.** Один сервер держит несколько независимых хранилищ; выбор — параметром `name`.
- **Внешние id.** Ваши id переводятся во внутренние (SHA-1), ключом файла может быть любая строка.
- **Загрузка частями и чтение по смещению.** Загрузка блоками с сессиями, чтение по offset, HTTP Range.
- **Прозрачное сжатие.** Файлы хорошо сжимаемых типов (текст, csv, json, xml, doc/xls, bmp, wav…) хранятся
  как `<id>.zip` и распаковываются при чтении. Включено по умолчанию, настраивать ничего не нужно.
- **Определение типа файла** по сигнатуре (магическим байтам) при скачивании.
- **Журнал изменений** для синхронизации и **очистка по TTL** старых файлов.
- **Адресация по содержимому.** `SaveAsHash` сохраняет файл под хешем содержимого (без дублей).

## Как хранятся файлы

Путь задаёт внутренний id (обычно SHA-1 от вашего id). При `TreeDepth = 3` и `ElementsCount = 6`
файл с id `a1b2c3d4…` лежит здесь:

```
<RootDirectory>/<имя хранилища>/a/1/b/2c3/a1b2c3d4…        (или a1b2c3d4….zip, если сжат)
```

Файл — это либо `<id>`, либо `<id>.zip`; если нет ни того, ни другого, файла нет. `TreeDepth` и
`ElementsCount` задают раскладку на диске: меняйте их только для нового, пустого хранилища
(для существующего — через API `changeDepth`).

## Быстрый старт

### Docker

```bash
docker run -d --name filestorage \
  -p 11580:11580 -p 11581:11581 \
  -v filestorage-data:/var/bsa/filestorage \
  bsacore/filestorageapihost
curl http://localhost:11580/api/v1/version
```

### Пакеты Linux (deb, rpm)

```bash
sudo apt install ./bsa-filestorage_<версия>_amd64.deb      # Debian, Ubuntu, Astra Linux
sudo dnf install ./bsa-filestorage-<версия>-1.x86_64.rpm   # RHEL, Rocky, Alma, Fedora, РЕД ОС
systemctl status bsa-filestorage
```

Сборка пакетов и раскладка файлов — в [Install/README.md](Install/README.md).

### Из исходников

```bash
dotnet run --project FileStorage.Api.Host
```

## Настройка

`filestorage.json` рядом с сервером (у пакетов — `/etc/bsa-filestorage/filestorage.json`):

```json
{
  "RootDirectory": "/var/bsa/filestorage",
  "ElementsCount": 6,
  "TreeDepth": 3,
  "Connection": { "Tcp": { "Address": "127.0.0.1", "Port": 11581 } }
}
```

Любой ключ переопределяется переменной окружения с префиксом `FILESTORAGE_` (`__` разделяет вложенные ключи),
например `FILESTORAGE_Connection__Tcp__Address=0.0.0.0`. Адрес HTTP задаётся в `appsettings.json`:
`FileStorage:Host` (по умолчанию `http://localhost:11580`) или переменной `FileStorage__Host`.

### Асинхронный TCP-клиент

Класс `AsyncTcpStorageClient` доступен в `FileStorage.Contracts.Rest.Impl` с версии 9.0.41.
Один экземпляр можно использовать для параллельных операций. Передавайте внутренние
идентификаторы файла и необязательной папки `folderId`. Для внешнего идентификатора
один раз вызовите `GetSha1Hash()`.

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

При подключении открывается один сокет, остальные создаются по мере необходимости.
По умолчанию доступно до четырёх соединений. Операция занимает соединение целиком.
Ожидание свободного места асинхронное, с поддержкой отмены. На подключение и рукопожатие
отведено 10 секунд, на каждую сетевую команду — 60 секунд.
При отмене или сбое передачи клиент закрывает её соединение. Запись могла завершиться
до потери подтверждения, поэтому автоматических повторов нет. При прерывании чтения
в выходном потоке может остаться часть файла. Пользовательские потоки остаются открытыми
и должны поддерживать отмену. Используйте `await using` для отмены и завершения операций.
Прежние синхронные службы по-прежнему выполняют запросы по одному на сокет.

### Ограничения TCP

Задайте переменные окружения перед запуском. Все соединения одного обработчика команд делят общие лимиты.

| Переменная | По умолчанию | Назначение |
| --- | ---: | --- |
| `FILESTORAGE_TcpLargeFrames` | 8 | Одновременная обработка кадров больше 8 КиБ |
| `FILESTORAGE_TcpHeavyOperations` | 16 | Параллельные Read, Write, Move, Delete и GetCount |
| `FILESTORAGE_TcpTransferTimeoutSeconds` | 60 | Тайм-аут в секундах для ожидания слота, приёма большого кадра и отправки ответа, отдельно для каждого этапа |
| `FILESTORAGE_TcpUploadIdleSeconds` | 1800 | Допустимая пауза между блоками каждой незавершённой загрузки в секундах |

Допустимые значения для лимитов от 1 до 1024, для тайм-аутов от 1 до 86400.
При недопустимом значении применяется настройка по умолчанию. Лимиты регулируют параллелизм,
общий расход памяти процесса также зависит от размера команд и числа соединений.

После OpenConnection отправляйте все блоки одной загрузки через одно соединение.
На нём может быть до 32 незавершённых загрузок. Если хотя бы одна превысила допустимую паузу,
сервер закрывает соединение. Если первый блок новой многоблочной загрузки занимает не менее
64 КиБ, сервер может держать один временный файл открытым между блоками. Лимит на процесс
составляет 16 таких файлов. Для остальных загрузок сервер открывает файл на каждый блок.
При отключении сервер удаляет незавершённые части, созданные этим соединением. Перед удалением
он сверяет размер и время записи, кроме случаев, когда открытый дескриптор Windows уже запрещает
стороннюю запись и удаление. После обрыва начните загрузку заново с новым SessionId.

Встроенные обработчики TCP выполняют дисковый ввод-вывод для Read и Write асинхронно,
включая сравнение, сжатие и заполнение кеша. Буферы повторно используются и для неполных
блоков. На диск попадают только декодированные байты. При сравнении временной копии от 1 МиБ
с существующим файлом сервер проверяет конец и середину. При различии сравнение завершается
досрочно. Пропуск замены требует полного совпадения содержимого.
При сравнении оба файла читаются параллельно в разные части общего буфера.
В ожидании команды сервер держит буфер приёма 1 КиБ на соединение. Для кадров свыше
8 КиБ сервер ждёт разрешения на обработку большого кадра до расширения буфера.
Открытие файлов, метаданные и переименование остаются синхронными.
Сторонние службы продолжают работать через существующие интерфейсы.

При выгрузке в поток TCP-клиент сразу запрашивает первый диапазон в 1 МиБ. Встроенный
сервер заполняет диапазон до конца файла. При коротком ответе запрос размера не нужен.
Если первый диапазон заполнен целиком, клиент уточняет размер для ограничения дальнейшего
чтения. Ответы старых серверов с файлом целиком поддерживаются.

### Сжатие (необязательно)

Сжатие включено со значениями ниже; секция `Compression` переопределяет только указанные в ней ключи.

```json
"Compression": {
  "Enabled": true,          // сжимать новые файлы; уже сжатые читаются в любом случае
  "MinSize": 4096,          // байт
  "MaxSize": 268435456,     // байт
  "MaxRatio": 0.9,          // архив остаётся, только если он не больше 90% от файла
  "Level": "Optimal",       // Optimal, Fastest, SmallestSize
  "CompressUnknown": false, // сжимать файлы неизвестного типа
  "Extensions": ["txt", "csv", "json", "xml", "html", "svg", "rtf", "ps", "doc", "xls", "ppt", "msg",
                 "bmp", "tif", "ico", "psd", "wav", "tar", "sqlite", "exe", "wasm", "ttf", "otf"]
}
```

Архивы больше 1 МБ при чтении распаковываются во временный каталог и хранятся там 5 минут после последнего
чтения, поэтому чтение частями не распаковывает архив заново.

## HTTP API

Базовые пути: `/api/v1/fileStorage` и `/api/v1/folderStorage`. Все методы принимают `name=<хранилище>`.
Методы папочного хранилища вместо `id` принимают `folderId` и `fileId`.

| Метод | Путь | Назначение |
|---|---|---|
| `POST` | `upload` | загрузка multipart; имя файла — внешний id (файловое хранилище) |
| `POST` | `upload-block` | бинарный блок с SHA-256 и подтверждением смещения |
| `POST` | `savebytes` | запись блока: `{ id, folderId, bytes, sessionId, close }` |
| `GET` | `stream?id=` | скачивание, поддерживает `Range` |
| `GET` | `stream/external?id=` | скачивание по внешнему id |
| `GET` | `getbytes?id=&offset=&count=` | чтение части файла |
| `GET` | `exists?id=`, `exists/External?id=` | есть ли файл |
| `GET` | `size?id=` | размер файла |
| `GET` | `external?id=` | внутренний id по внешнему |
| `GET` | `delete?id=`, `delete/external?id=` | удаление |
| `GET` | `move?folderId=&toFolderId=&fileId=` | перенос файла в другую папку (папочное хранилище) |
| `GET` | `clearTtl?daysAgo=` | удаление файлов старше N дней (папочное хранилище) |
| `GET` | `count`, `list` | число файлов, имена хранилищ |
| `GET` | `path?id=` | полный путь на диске сервера |
| `GET` | `changeDepth?newDepth=` | смена глубины дерева хранилища |
| `GET` | `/api/v1/version` | версия сервера |

API не проверяет доступ: открывайте порты 11580 и 11581 только в доверенной сети.

## Клиенты .NET

```bash
dotnet add package FileStorage.Contracts.Rest.Impl
```

```csharp
var settings = new RestClientResponseSettings { Host = "http://localhost:11580/" };
IFileStorageRestService files = new FileStorageRestService(settings);

using (var input = File.OpenRead("report.csv"))
{
    var id = files.Upload("report-2026.csv", input, "reports");   // один multipart-запрос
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

Для чтения части файла `FileStorageRestService.GetBytes` и перегрузка
`FolderStorageRestService.Read` со смещением отправляют один GET к `stream` с заголовком Range.
Клиент проверяет ответ HTTP 206 и читает байты прямо в результирующий массив.
За концом файла возвращается пустой массив, для отсутствующего файла возвращается `null`.
Если сервер игнорирует Range (200) или отвечает 404 либо 405, клиент один раз
запрашивает `getbytes` в формате JSON/Base64 в пределах общего таймаута.

При чтении целого файла в поток клиент выполняет один GET к `stream`. При HTTP 404 или 405
он проверяет размер и при наличии файла использует прежний маршрут `getbytes`.
Конкретные REST-клиенты поддерживают асинхронное чтение с отменой.

```csharp
var httpFiles = new FileStorageRestService(settings);
var httpFolders = new FolderStorageRestService(settings);
await httpFiles.WriteToStreamAsync(internalId, "reports", output, token);
await httpFolders.ReadAsync("document-42", "scan.pdf", "attachments", scanOutput, token);
```

Таймаут HttpClient распространяется на всю операцию копирования. При отмене в выходном
потоке могут остаться полученные данные. Клиент оставляет этот поток открытым.
Для ручного чтения используйте `OpenReadAsync` и освободите полученный поток после чтения.

### Возобновляемая загрузка по HTTP

Потоковые перегрузки SaveBytes и Write отправляют до 16 МиБ одним POST. Для больших
файлов и потоков без перемотки размер блока равен 8 МиБ. Для каждой новой потоковой загрузки
создавайте уникальный идентификатор сессии и сохраняйте его до начала передачи.

Начиная с клиента 9.0.45 и сервера 6.0.23 непустые массивы до 16 МиБ включительно
передаются одним бинарным POST к `save-binary` с проверкой SHA-256. Сервер завершает
указанную сессию записи так же, как `savebytes`. При ответе 404 или 405 клиент
переходит на JSON. После таймаута или ошибки сервера запись автоматически
не повторяется. Для пустых массивов и массивов свыше 16 МиБ сохраняется JSON.
Для больших файлов и возобновляемых загрузок используйте поток.

```csharp
var session = Guid.NewGuid().ToString("N");
await httpFiles.SaveBytesAsync(internalId, "reports", input, session, token);
await httpFolders.WriteAsync("document-42", "scan.pdf", "attachments", scanInput,
    Guid.NewGuid().ToString("N"), token);
```

Чтобы продолжить прерванную загрузку, заново откройте тот же файл с исходной позиции
и повторите вызов с тем же идентификатором сессии и размером блоков. Клиент отправит
первый блок, проверит цепочку SHA-256 подтверждённой части и пропустит её остальные
блоки. Поток должен оставаться неизменным. Поток без перемотки требует временного
файла на один блок. Клиент оставляет входной поток открытым. Пустой поток пропускается.

Начиная с версии 6.0.21 сервер сохраняет незавершённые загрузки и подтверждения в
`RootDirectory/.fs-http-v1`. Сохраняйте этот каталог между перезапусками на одном
томе с файлами хранилища. На каждый корневой каталог допускается один серверный
процесс с эксклюзивной блокировкой. При первом обращении к восстановленной сессии
сервер проверяет цепочку SHA-256. Срок хранения по умолчанию составляет 30 минут
от последнего принятого блока (`FILESTORAGE_HttpUploadSessionSeconds`). После
истечения срока или вытеснения подтверждения повторный вызов может начать загрузку заново.

`FILESTORAGE_HttpUploadTempBytes` задаёт общую квоту в байтах (по умолчанию 137438953472,
или 128 ГиБ). Учитываются незавершённые файлы, резерв под активные блоки и оценка
места под ZIP. При HTTP 507 освободите место или увеличьте квоту и возобновите сессию.
Служебные записи, накладные расходы файловой системы, буферы клиента и готовые файлы
в квоту не входят. Сервер перемещает готовый файл без промежуточного копирования.
При сжатии дополнительно создаётся архив. При 404 или 405 на первом запросе
клиент использует старый savebytes без автоматических повторов и возобновления.

Начиная с 6.0.22, для одноблочных загрузок до 64 КиБ включительно сервер
сохраняет подтверждения в `receipts.v1` внутри каталога сессий. Сохраняйте его
вместе с остальными файлами сессий. Максимальный размер файла подтверждений
составляет 48 МиБ вне квоты данных. Версия 6.0.21 не читает этот формат.
Параметр `FILESTORAGE_HttpUploadSmallParallel` ограничивает число одновременных
записей малых загрузок во временные файлы (по умолчанию 2, от 1 до 512). Общий лимит
`FILESTORAGE_HttpUploadParallel` продолжает действовать. При временной блокировке
файла сервер повторяет открытие. Если конфликт сохраняется, HTTP 503 позволяет
повторить тот же блок с прежними смещением и идентификатором сессии.

Встроенный клиент ограничивает подключение 10 секундами, простой передачи 60 секундами,
ожидание ответа 120 секундами. Общий срок по умолчанию не ограничен. У внешнего
HttpClient и прокси действуют также их собственные ограничения.

TCP-клиенты (`TcpFileStorageService`, `TcpFolderStorageService`) реализуют те же интерфейсы поверх
TCP-протокола команд. С [Service.Registry](https://www.nuget.org/packages/Service.Registry) клиенты создаются
по имени: `new ServiceRegistryFactory().CreateRest<IFileStorageRestService>()`.

## Библиотека напрямую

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
    using var stream = storage.GetStream("contract-17");   // сжатые файлы распаковываются прозрачно
}

using var photo = File.OpenRead("photo.jpg");
var token = storage.SaveAsHash(photo); // id = SHA-1 содержимого
```

### Асинхронные файловые операции

В классах FileStorage и FolderStorage доступны SaveAsync (поток или массив байтов),
SaveStreamAsync (возвращает FileToken), AppendAsync, ReadAsync и CopyToAsync.
В FileStorage также есть SaveAsHashAsync и GetHashAsync. Все методы принимают CancellationToken.
Существующие интерфейсы сохранены. Для одновременного запуска примеров используйте разные имена хранилищ.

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

Потоки вызывающего кода остаются открытыми. ReadAsync заполняет диапазон до конца файла.
При отсутствии файла возникает FileNotFoundException. Отмена сохранения до публикации оставляет
прежний файл на месте. При отмене прямого дописывания часть данных может сохраниться.
Открытие файла, операции с метаданными, переименование и фиксация в журнале синхронные.
Асинхронное чтение сжатых данных выполняется напрямую из ZIP.

FILESTORAGE_ArchiveCacheBytes задаёт лимит логического размера распакованных копий на процесс
при запуске. По умолчанию доступен 1 ГиБ, ноль отключает дисковый кеш. Если для файла больше
1 МиБ места в кеше нет, GetStream читает ZIP напрямую. Перемотка назад при этом повторяет
распаковку с начала. Копии удаляются после пяти минут простоя.

## Лицензия

[BSD-2-Clause](LICENSE). Страница проекта: http://bsasearch.ru/filestorage.html
