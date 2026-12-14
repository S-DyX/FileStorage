FROM alt:p11 AS p11
RUN apt-get update && apt-get install -y rpm-build && useradd -m builder
FROM alt:p10 AS p10
RUN apt-get update && apt-get install -y rpm-build && useradd -m builder
FROM rockylinux:9 AS rpm
RUN dnf install -y rpm-build && dnf clean all
FROM debian:bookworm-slim AS deb
RUN dpkg-deb --version
