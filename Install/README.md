# FileStorage API 10.0.2 для Linux x86-64

## Единая сборка

В корне репозитория запустите PowerShell 7. Нужны SDK .NET 10, Docker с Linux-контейнерами и BuildKit, доступ к NuGet, реестрам образов и репозиториям дистрибутивов.

```powershell
pwsh -NoProfile -File ./Install/build-all.ps1 -Version 10.0.2 -TestUpgrade
# Только отдельные цели из PowerShell 7
./Install/build-all.ps1 -Version 10.0.2 -Targets p10,p11
```

По умолчанию в `artefacts/FS-44 Обновление пакетов и HealthCheck/10.0.2` создаются пять поставок, docker/docker-compose.yml и SHA256.txt. Путь можно задать параметром `-OutDir`. Повторный запуск заменяет одноимённые файлы и локальные теги. Для выборочной сборки создаётся отдельный список хешей. Основной список после частичной пересборки относится к предыдущей полной поставке.

| Цель | Среда установки | Путь |
|---|---|---|
| deb | Debian 12 | deb/*.deb |
| rpm | Rocky Linux 9 | rpm/*.rpm |
| p10 | ALT p10 | altlinux/p10/*.rpm |
| p11 | ALT p11 | altlinux/p11/*.rpm |
| docker | Ubuntu 24.04 runtime-deps | docker/*.tar |

Скрипт один раз публикует linux-x64 с .NET внутри. При обновлении рантайма пересоберите поставку. Для ALT используются отдельный заголовок SPEC и общие с Rocky сценарии службы. Устанавливайте RPM для своей ветки. Проверка выполняет установку в чистый слой с системными зависимостями, запуск ExecStart от bsafilestorage, HTTP GET count, проверку ответа на TCP OpenConnection и остановку по SIGTERM. В контейнерах systemd не работает как PID 1. Для проверки автозапуска на целевой ОС используйте systemctl после установки и перезагрузки. Внешняя публикация отсутствует.

## Проверка обновления

Ключ `-TestUpgrade` проверяет переход с 10.0.1 на 10.0.2. По умолчанию предыдущие пакеты берутся из `artefacts/FS-43 Сборка Linux и Docker/10.0.1`. Для другой версии укажите `-PreviousDir` с каталогом, имя которого совпадает с версией. Выбирайте только доверенные пакеты и образы. Для Compose используется уже загруженный локальный тег предыдущей версии или, если его нет, архив из предыдущего каталога. Без этого ключа выполняется сборка с проверками чистой установки.

Тест изменяет appsettings.json, filestorage.json и nlog.config только в одноразовых контейнерах. Он записывает файл, прерывает загрузку после подтверждения первого блока, завершает сервер через SIGTERM и вызывает установленный FileStorageLog для построения снимка. После обновления пакета проверяет SHA-256 конфигурации и дерева данных до повторного запуска, затем проверяет чтение, продолжение загрузки и число файлов. После удаления приложения сравнивает хеши данных повторно. Для Compose тест создаёт изолированный проект и удаляет только его тестовые тома.

## Установка из каталога версии

```bash
sha256sum -c SHA256.txt
# Выполните одну команду для своей ОС
sudo apt install ./deb/bsa-filestorage_10.0.2_amd64.deb
sudo dnf install ./rpm/bsa-filestorage-10.0.2-1.el9.x86_64.rpm
sudo apt-get install ./altlinux/p10/bsa-filestorage-10.0.2-alt1.p10.x86_64.rpm
sudo apt-get install ./altlinux/p11/bsa-filestorage-10.0.2-alt1.p11.x86_64.rpm
sudo systemctl status bsa-filestorage
```

## Docker Compose

Из каталога версии выполните

```bash
docker load -i docker/bsa-filestorage-10.0.2.tar
docker compose -p bsa-filestorage -f docker/docker-compose.yml up -d --wait
docker compose -p bsa-filestorage -f docker/docker-compose.yml ps
```

Сохраняйте имя проекта между версиями. Данные и логи находятся в отдельных именованных томах. Для остановки используйте `down` без `--volumes`. При переходе с одиночного контейнера сначала остановите его, затем укажите существующий том через дополнительный файл Compose и передайте его вторым параметром `-f` при каждом запуске.

```yaml
volumes:
  data:
    external: true
    name: filestorage-data
```

Публикация портов по умолчанию ограничена 127.0.0.1. Переменные HTTP_PORT и TCP_PORT меняют внешние порты. Значения по умолчанию для CPU_LIMIT, MEMORY_LIMIT и MIN_FREE_BYTES равны 2, 1g и 1048576. Проверка образа обращается к порту 11580 внутри контейнера. Политика unless-stopped перезапускает завершившийся процесс. Статус unhealthy сам по себе не перезапускает контейнер.

## Проверки состояния

| GET | Условие ответа 200 |
|---|---|
| /health/live | HTTP-сервер отвечает |
| /health/storage | В корневом каталоге хватает места, временный файл можно создать, записать и прочитать |
| /health/ready | Хост запущен, обработчик TCP работает, хранилище доступно и остановка не началась |

Ответы Healthy и Unhealthy (503) не раскрывают путей или текста исключений. Проверка хранилища общая для запросов в течение пяти секунд. В пакетах порог задаётся через Health:MinimumFreeBytes в appsettings.json или Health__MinimumFreeBytes в окружении. По умолчанию это 1 байт. Проба проверяет доступность, долговечность записи при отключении питания она не измеряет.

## Docker без Compose

```bash
docker load -i docker/bsa-filestorage-10.0.2.tar
docker run -d --name bsa-filestorage --restart unless-stopped \
  -p 127.0.0.1:11580:11580 -p 127.0.0.1:11581:11581 \
  -v filestorage-data:/var/bsa/filestorage bsa-filestorage:10.0.2
curl -f 'http://127.0.0.1:11580/api/v1/filestorage/count?name=smoke'
```

Отдельная сборка Docker из исходников возможна из корня репозитория через `docker build --platform linux/amd64 -t bsa-filestorage:10.0.2 -f FileStorage.Api.Host/Dockerfile .`.

## Отдельные скрипты DEB и RPM

Пакет `bsa-filestorage` ставит API в `/opt/bsa-filestorage` и запускает его как службу systemd `bsa-filestorage`
от системного пользователя `bsafilestorage`.

### Сборка DEB

Нужны `dpkg-deb` и .NET SDK целевой версии проекта (сейчас `net10.0`). Проще всего собирать в контейнере SDK
(образ на Ubuntu 24.04, `dpkg-deb` в нём есть), из PowerShell:

```powershell
cd D:\Work\FileStorage
docker run --rm -v "${PWD}:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0-noble bash Install/build-deb.sh
```

Или в Linux / WSL (Ubuntu, не служебный дистрибутив `docker-desktop`):

```bash
cd /mnt/d/Work/FileStorage
./Install/build-deb.sh                          # framework-dependent, linux-x64
SELF_CONTAINED=true ./Install/build-deb.sh      # с рантаймом .NET внутри пакета
RID=linux-arm64 ./Install/build-deb.sh          # для arm64
```

Готовый пакет: `Install/out/bsa-filestorage_<версия>_<arch>.deb`. Версия берётся из `<Version>` в
`FileStorage.Api.Host.csproj` (или из переменной `VERSION`).

Если публикация уже сделана (например, в Visual Studio под `linux-x64`), её можно передать без повторного `dotnet publish`:

```bash
PUBLISH_DIR=/mnt/d/Work/FileStorage/FileStorage.Api.Host/bin/Release/net10.0/linux-x64/publish ./Install/build-deb.sh
```

### Установка DEB

```bash
sudo apt install ./bsa-filestorage_10.0.2_amd64.deb   # подтянет aspnetcore-runtime-<версия .NET проекта>
systemctl status bsa-filestorage
journalctl -u bsa-filestorage -f
```

HTTP API: `http://<сервер>:11580/api/v1/filestorage/...` и `.../api/v1/folderStorage/...`;
TCP-сервер команд — порт `11581`.

## Где что лежит

| Путь | Что |
|---|---|
| `/opt/bsa-filestorage` | приложение; конфиги здесь — ссылки на `/etc/bsa-filestorage` |
| `/etc/bsa-filestorage/appsettings.json` | адрес и порт HTTP (`FileStorage:Host`, по умолчанию `http://+:11580`) |
| `/etc/bsa-filestorage/filestorage.json` | хранилище: `RootDirectory` = `/var/bsa/filestorage`, глубина дерева, адрес и порт TCP (`Connection:Tcp`, по умолчанию `0.0.0.0:11581`) |
| `/etc/bsa-filestorage/nlog.config` | логирование (серверный вариант из `Install/config/nlog.config`) |
| `/var/bsa/filestorage` | файлы хранилищ (домашняя папка пользователя `bsafilestorage`) |
| `/var/log/bsa/FileStorage.Api.Host` | логи NLog: `Info.log`, `Errors.log` и их архивы (по кругу, 10 МБ × 50 файлов) |

Файлы в `/etc/bsa-filestorage` — conffiles: при обновлении пакета dpkg сохраняет локальные изменения
(и спрашивает, если в новой версии файл тоже изменился). После правки конфигурации:
`sudo systemctl restart bsa-filestorage`.

## Обновление и удаление

Перед обновлением сделайте резервную копию конфигурации и данных после штатной остановки. Не запускайте две версии с общим томом. После установки проверьте `systemctl status bsa-filestorage` и `curl -f http://127.0.0.1:11580/health/ready`.

- RPM при обновлении останавливает активную службу перед заменой файлов и запускает её после установки. Сценарий старого RPM 10.0.1 может вызвать дополнительный try-restart.
- DEB сохраняет состояние службы через prerm начиная с 10.0.2. При переходе с 10.0.1 старый prerm не записывает состояние, поэтому postinst ориентируется на is-enabled. Вручную остановленная служба с включённым автозапуском может запуститься. Проверьте состояние после установки.
- Для неинтерактивного обновления DEB с сохранением локальных правок используйте `sudo apt-get -o Dpkg::Options::="--force-confold" install ./deb/bsa-filestorage_10.0.2_amd64.deb`. Проверьте новые настройки в .dpkg-dist или .rpmnew, если такие файлы появились.
- `apt remove bsa-filestorage` — удаляет приложение и службу; конфигурация, файлы хранилищ и логи остаются.
- `apt purge bsa-filestorage` — дополнительно удаляет конфигурацию и логи. Пользователь `bsafilestorage` сохраняется для привязки данных к UID.
  **Файлы хранилищ в `/var/bsa/filestorage` не удаляются никогда** — только вручную.

## Замечания

- Приложение пишет только в `RootDirectory` и в логи, поэтому `/opt/bsa-filestorage` принадлежит root.
- `/var/bsa` и `/var/log/bsa` могут быть общими с другими службами BSA: пакет меняет владельца только у своих папок
  `/var/bsa/filestorage` и `/var/log/bsa/FileStorage.Api.Host`.
- HTTP API и TCP-сервер не проверяют доступ и слушают все интерфейсы. Доступ к портам 11580 и 11581
  стоит ограничить межсетевым экраном; чтобы TCP-сервер был доступен только локально, укажите
  `"Address": "127.0.0.1"` в `filestorage.json`.
- Сжатие включено по умолчанию, настраивать ничего не нужно: файлы хорошо сжимаемых типов (текст, csv, json, xml,
  doc/xls, bmp, wav и др.) хранятся архивом `<id>.zip`, если архив не больше 90% исходного размера. Необязательная
  секция `Compression` в `filestorage.json` переопределяет значения (`Enabled`, `MinSize`, `MaxSize`, `MaxRatio`,
  `Level`, `CompressUnknown`, `Extensions`).
  При чтении архив распаковывается прозрачно; крупные файлы (больше 1 МБ) распаковываются во временный каталог
  (`/tmp/filestorage-archives`) и держатся там 5 минут после последнего чтения. Выключение (`"Enabled": false`)
  действует только на новые файлы — уже сжатые продолжают читаться.
- `TreeDepth` и `ElementsCount` задают раскладку файлов на диске: меняйте их только для нового, пустого хранилища.
  Для существующего — через `changeDepth` API (глубина сохраняется в `depth.config` в каталоге хранилища).
- Логирование в пакете (и в Docker-образе) — `Install/config/nlog.config`, а не `nlog.config` проекта (там уровень Trace
  для отладки): в `Info.log` пишется Info и выше (в том числе строка на каждый HTTP-запрос), в `Errors.log` — ошибки;
  в журнал systemd — только предупреждения, ошибки и запуск/остановка. Служебные сообщения ASP.NET Core
  ниже Warning отбрасываются. Для отладки поднимите подробность в `/etc/bsa-filestorage/nlog.config`
  (`minlevel="Trace"`): NLog перечитывает файл сам, перезапуск не нужен.
- Логи пишутся по кругу: файл до 10 МБ, затем он уходит в архив `Info.00.log` (самый новый) … `Info.48.log`;
  на каждый лог не больше 50 файлов, то есть не больше 500 МБ. Чистить их вручную не нужно.
- Зависимость пакета — `aspnetcore-runtime-<версия>` по `<TargetFramework>` проекта (для `net10.0` — `aspnetcore-runtime-10.0`).
  Для систем без этого пакета используйте SELF_CONTAINED=true.

## Пакет rpm (RHEL, Rocky, Alma, Fedora, РЕД ОС)

Файлы: `build-rpm.sh` и `rpm/bsa-filestorage.spec`. Раскладка, служба, пользователь и конфигурация те же, что у deb
(конфиги — `%config(noreplace)`, сохраняются при обновлении; юнит — `/usr/lib/systemd/system`).

```powershell
cd D:\Work\FileStorage
docker run --rm -v "${PWD}:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0-noble bash Install/build-rpm.sh
```

Скрипт сам ставит `rpmbuild` в контейнер (пакет `rpm`). Результат: `Install\out\bsa-filestorage-<версия>-1.x86_64.rpm`.
Те же переменные: `SELF_CONTAINED=true`, `RID=linux-arm64`, `VERSION`, `PUBLISH_DIR`.

```bash
sudo dnf install ./bsa-filestorage-10.0.2-1.x86_64.rpm   # подтянет aspnetcore-runtime-10.0
systemctl status bsa-filestorage
```

- `dnf remove bsa-filestorage` — служба останавливается и удаляется; изменённые конфиги сохраняются как `*.rpmsave`,
  файлы хранилищ в `/var/bsa/filestorage` и логи остаются.
