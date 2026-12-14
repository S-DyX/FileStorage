FROM debian:bookworm-slim AS debbase
RUN apt-get update && apt-get install -y --no-install-recommends adduser libssl3 libicu72
FROM debbase AS deb
COPY *.deb /tmp/
RUN dpkg -i /tmp/*.deb && dpkg-query -W bsa-filestorage

FROM rockylinux:9 AS rpmbase
RUN dnf install -y systemd shadow-utils libicu && dnf clean all
FROM rpmbase AS rpm
COPY *.rpm /tmp/
RUN rpm -Uvh /tmp/*.rpm && rpm -q bsa-filestorage

FROM alt:p10 AS p10base
RUN apt-get update && apt-get install -y $(apt-cache search '^libicu[0-9]' | awk 'NR==1 {print $1}') libssl1.1 systemd
FROM p10base AS p10
COPY *.rpm /tmp/
RUN rpm -Uvh /tmp/*.rpm && rpm -q bsa-filestorage

FROM alt:p11 AS p11base
RUN apt-get update && apt-get install -y libicu74 libssl3 systemd
FROM p11base AS p11
COPY *.rpm /tmp/
RUN rpm -Uvh /tmp/*.rpm && rpm -q bsa-filestorage
