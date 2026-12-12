#!/bin/sh
# Sets up the two services after their files are in place, for the .deb (postinst) and for
# service/install-linux-service.sh (the .tar.gz). Run as root:
#
#   configure-services.sh install                  first install: accounts, folders, website password, enable and start
#   configure-services.sh upgrade                  the same, but restart the services only if they were running
#   configure-services.sh new-website-password     a new website password for both, then restart them
#
# Layout: programs in /opt/meshcore-computer-client/{api,web}, settings in /etc/meshcore-computer-client/{api,web},
# data in /var/lib/meshcore-computer-client/{api,web}. Each service runs as its own system user, meshcore-api and
# meshcore-web.
#
# The website password: the API makes it and the website stores it, each encrypted with its own keys in
# appsettings.Local.json next to its settings. The two commands run as each service's user (the keys are readable by
# that user only), and the password goes from one to the other through a pipe: never on a command line, never on disk
# unencrypted, never shown.
set -eu

NAME=meshcore-computer-client
OPT=/opt/$NAME
ETC=/etc/$NAME
VAR=/var/lib/$NAME
mode=${1:-}
case "$mode" in install|upgrade|new-website-password) ;; *) echo "usage: $0 install|upgrade|new-website-password" >&2; exit 2 ;; esac
[ "$(id -u)" -eq 0 ] || { echo "Run this as root (sudo)." >&2; exit 1; }

# ---- Accounts ----------------------------------------------------------------------------------------------------
for part in api web; do
    user=meshcore-$part
    if ! getent passwd "$user" >/dev/null 2>&1; then
        useradd --system --user-group --home-dir "$VAR/$part" --no-create-home --shell /usr/sbin/nologin "$user"
    fi
done
# USB radios: members of dialout may open serial ports. Only the API talks to the radio.
if getent group dialout >/dev/null 2>&1; then
    usermod -aG dialout meshcore-api
fi

# ---- Folders -----------------------------------------------------------------------------------------------------
if [ ! -d "$VAR" ]; then
    mkdir -p "$VAR"
    chmod 755 "$VAR"
else
    chmod a+x "$VAR" # the services only pass through it (1.x kept its data here: its files keep their own modes)
fi
for part in api web; do
    user=meshcore-$part
    mkdir -p "$VAR/$part" "$ETC/$part"
    chown "$user:$user" "$VAR/$part"
    chmod 750 "$VAR/$part"
    # The settings folder: root's, and the service's group may add appsettings.Local.json (the password commands run
    # as the service's user). The running service can't write it: systemd makes /etc read-only to it.
    chown "root:$user" "$ETC/$part"
    chmod 770 "$ETC/$part"
    if [ -f "$ETC/$part/appsettings.json" ]; then
        chown "root:$user" "$ETC/$part/appsettings.json"
        chmod 640 "$ETC/$part/appsettings.json"
    fi
    if [ -f "$ETC/$part/appsettings.Local.json" ]; then
        chown "$user:$user" "$ETC/$part/appsettings.Local.json"
        chmod 600 "$ETC/$part/appsettings.Local.json"
    fi
done

# 1.x ran as one service, meshcore-computer-client; it would hold the radio and the ports.
if [ -d /run/systemd/system ] && systemctl list-unit-files meshcore-computer-client.service >/dev/null 2>&1 \
    && systemctl list-unit-files meshcore-computer-client.service | grep -q meshcore-computer-client; then
    systemctl disable --now meshcore-computer-client.service 2>/dev/null || true
fi

# ---- The website password ----------------------------------------------------------------------------------------
# A program's command, as its service's user, in its settings folder (its content root), with its data folder.
as_api() {
    (cd "$ETC/api" && runuser -u meshcore-api -- env HOME="$VAR/api" DOTNET_ENVIRONMENT=Production \
        DOTNET_BUNDLE_EXTRACT_BASE_DIR="$VAR/api/.net" "$OPT/api/MeshCore.Api" "$@" "--MeshCore:DataDirectory=$VAR/api")
}
as_web() {
    (cd "$ETC/web" && runuser -u meshcore-web -- env HOME="$VAR/web" DOTNET_ENVIRONMENT=Production \
        DOTNET_BUNDLE_EXTRACT_BASE_DIR="$VAR/web/.net" "$OPT/web/MeshCore.Web" "$@" "--Web:DataDirectory=$VAR/web")
}

# --status: 0 = a password it can use, 3 = none, 4 = one it can't use. Nothing secret is printed.
api_ok=0; web_ok=0
as_api website-password --status >/dev/null 2>&1 || api_ok=$?
as_web api-password --status >/dev/null 2>&1 || web_ok=$?
if [ "$mode" = new-website-password ] || [ "$api_ok" != 0 ] || [ "$web_ok" != 0 ]; then
    as_api website-password --quiet --file "$ETC/api/appsettings.Local.json" \
        | as_web api-password --stdin --file "$ETC/web/appsettings.Local.json" >/dev/null
    api_ok=0; web_ok=0
    as_api website-password --status >/dev/null 2>&1 || api_ok=$?
    as_web api-password --status >/dev/null 2>&1 || web_ok=$?
    if [ "$api_ok" != 0 ] || [ "$web_ok" != 0 ]; then
        echo "Setting up the website password didn't work (API: $api_ok, website: $web_ok). See docs/WEBSITE-PASSWORD.md." >&2
        exit 1
    fi
    for part in api web; do
        chown "meshcore-$part:meshcore-$part" "$ETC/$part/appsettings.Local.json"
        chmod 600 "$ETC/$part/appsettings.Local.json"
    done
    echo "The website password is set up: both services have it, encrypted. It isn't shown anywhere."
fi

# ---- Services ----------------------------------------------------------------------------------------------------
[ -d /run/systemd/system ] || exit 0 # a container or chroot without systemd: nothing to start
systemctl daemon-reload
case "$mode" in
    install)
        systemctl enable meshcore-api.service meshcore-web.service
        systemctl restart meshcore-api.service meshcore-web.service
        ;;
    upgrade)
        # The new programs (and a new password, if one was made): restart what was running; leave off what you
        # turned off.
        systemctl try-restart meshcore-api.service meshcore-web.service
        ;;
    new-website-password)
        systemctl try-restart meshcore-api.service meshcore-web.service
        ;;
esac
