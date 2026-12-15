# Build from the repository, or use the shared linux-x64 publish from build-all.ps1.
ARG SOURCE=localbuild
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS sdk
WORKDIR /src
COPY FileStorage.Api.Host/ FileStorage.Api.Host/
COPY FileStorage.Core/ FileStorage.Core/
COPY FileStorage.Contracts.Impl/ FileStorage.Contracts.Impl/
COPY Shared/ Shared/
COPY References/ References/
RUN dotnet publish FileStorage.Api.Host/FileStorage.Api.Host.csproj -c Release -r linux-x64 --self-contained true -p:GeneratePackageOnBuild=false -p:DebugType=None -o /publish

FROM scratch AS localbuild
COPY --from=sdk /publish/ /
FROM ${SOURCE} AS binaries

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble AS final
WORKDIR /app
COPY --from=binaries / ./
COPY Install/config/ ./
RUN chmod 755 FileStorage.Api.Host && mkdir -p /var/bsa/filestorage /var/log/bsa/FileStorage.Api.Host \
    && chown "$APP_UID" /var/bsa/filestorage /var/log/bsa/FileStorage.Api.Host
EXPOSE 11580 11581
VOLUME ["/var/bsa/filestorage"]
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 CMD ["/app/FileStorage.Api.Host", "--healthcheck"]
ENTRYPOINT ["/app/FileStorage.Api.Host"]
