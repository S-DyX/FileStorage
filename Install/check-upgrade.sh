#!/bin/bash
# Called only by test-upgrade.ps1 in a fresh disposable container.
set -euo pipefail
app=/opt/bsa-filestorage
data=/var/bsa/filestorage
cfg=/etc/bsa-filestorage
save_data() {
    find "$data" -type f -exec sha256sum {} + | LC_ALL=C sort > /tmp/content.sha
    cat /tmp/content.sha
    grep -q '/Log/.*\.log$' /tmp/content.sha
    grep -q '/index.snapshot$' /tmp/content.sha
}
install_version() {
    if [ "$kind" = deb ]; then
        dpkg --force-confold -i "/$1.deb"
        actual=$(dpkg-query -W -f='${Version}' bsa-filestorage)
    else
        rpm -Uvh "/$1.rpm"
        actual=$(rpm -q --qf '%{VERSION}' bsa-filestorage)
    fi
    test "$actual" = "$2"
}
case "$1" in
    seed)
        install_version old "$2"
        # Change all three conffiles without changing the ports.
        sed -i '1a\  "UpgradeMarker": "keep",' "$cfg"/{appsettings,filestorage}.json
        echo '<!-- keep FS-44 -->' >> "$cfg/nlog.config"
        sha256sum "$cfg"/{appsettings.json,filestorage.json,nlog.config} > /tmp/config.sha
        ;;
    start)
        cd "$app"
        ./FileStorage.Api.Host > /tmp/api.log 2>&1 &
        echo $! > /tmp/api.pid
        wait "$!"
        touch /tmp/api.stopped
        ;;
    stop)
        kill -TERM "$(cat /tmp/api.pid)"
        for i in {1..600}; do
            if test -f /tmp/api.stopped; then
                rm -f /tmp/api.stopped
                exit 0
            fi
            sleep 0.1
        done
        exit 1
        ;;
    upgrade)
        save_data
        grep -q '\.part$' /tmp/content.sha
        install_version new "$2"
        sha256sum -c /tmp/config.sha
        sha256sum -c /tmp/content.sha
        for file in appsettings.json filestorage.json nlog.config; do
            test "$(readlink "$app/$file")" = "$cfg/$file"
        done
        ;;
    remove)
        save_data
        if [ "$kind" = deb ]; then dpkg -r bsa-filestorage; else rpm -e bsa-filestorage; fi
        test ! -e "$app/FileStorage.Api.Host"
        sha256sum -c /tmp/content.sha
        ;;
    *) exit 2 ;;
esac
