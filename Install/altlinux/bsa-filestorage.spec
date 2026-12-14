# build-rpm.sh appends the common service lifecycle and file list.
Name: bsa-filestorage
Version: %pkgversion
Release: alt1.%branch
Summary: BSA FileStorage HTTP and TCP server
License: BSD-2-Clause
Group: System/Servers
AutoReqProv: no
Requires: %pkgrequires
Requires(pre): shadow-utils
Requires: systemd

# Preserve the ready-to-run .NET runtime and its native symbols.
%set_verify_elf_method skip
%define __strip /bin/true
%define _find_debuginfo_method none

%description
Self-contained FileStorage API for ALT Linux.

%install
mkdir -p %buildroot
cp -a %stagedir/. %buildroot/
