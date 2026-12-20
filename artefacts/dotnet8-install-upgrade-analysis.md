# dotnet8-install-upgrade-analysis — FileStorage
20.12.2026 · КС24 · Сборка и запуск проверены

В FileStorage.Api.Host.csproj добавлен net8.0 вместе с net10.0. Обе платформы собраны в Release. На .NET 10 прошли 2 проверки HostedHealthChecksSeparateLivenessFromStorage. Публикация FileStorage в контейнере ASP.NET Core 8.0.34 ответила HTTP 200 на GET /health/live. Полный цикл записи и чтения файлов не проверялся.

Сборка для Linux x64 с общим runtime .NET 8 опубликована в репозитории cs2024 в CDDiskPack/CDDisk_src/opt/r7-office/.net8. Для публикации нужно явно указывать платформу через -f. Использованы штатные конфигурации КС24.
