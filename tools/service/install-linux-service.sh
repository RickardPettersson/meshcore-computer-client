#!/bin/sh
# Installs (or updates) MeshCore as two systemd services, meshcore-api and meshcore-web, from the unpacked .tar.gz.
# On Ubuntu, Debian and Raspberry Pi OS the .deb does the same and is easier: sudo apt install ./meshcore-...deb
#
#   sudo ./service/install-linux-service.sh                      install or update
#   sudo ./service/install-linux-service.sh --new-website-password   install or update, with a new website password
#   sudo ./service/install-linux-service.sh --uninstall          stop and remove the services (keeps settings and data)
#
# It also installs meshcore-bridge, the radio bridge, off until you set it up on the radio's computer:
#   sudo /opt/meshcore-computer-client/configure-services.sh bridge-api-password --api-url wss://<the API>:5083 --thumbprint <x>
# (and on the API's computer: sudo /opt/meshcore-computer-client/configure-services.sh bridge-password).
#
# The same layout as the .deb: programs in /opt/meshcore-computer-client, settings in /etc/meshcore-computer-client/
# {api,web}/appsettings.json (kept on update), data in /var/lib/meshcore-computer-client/{api,web}. Each service runs
# as its own system user, and the website password is set up once, encrypted on both sides. See docs/install-linux.md.
#
# Coming from 1.x installed with its install-linux-service.sh (the "meshcore" service in /opt/meshcore)? This stops and
# removes that service and brings its data over (docs/UPGRADE-1X.md). /opt/meshcore itself is left as it was.
set -eu

NAME=meshcore-computer-client
OPT=/opt/$NAME
ETC=/etc/$NAME
UNITS=/etc/systemd/system
SRC=$(cd "$(dirname "$0")/.." && pwd)

[ "$(id -u)" -eq 0 ] || { echo "Run this with sudo." >&2; exit 1; }
command -v systemctl >/dev/null 2>&1 || { echo "This computer has no systemd. Start the programs with ./start-platform.sh instead." >&2; exit 1; }

if [ "${1:-}" = "--uninstall" ]; then
    systemctl disable --now meshcore-web.service meshcore-bridge.service meshcore-api.service 2>/dev/null || true
    rm -f "$UNITS/meshcore-api.service" "$UNITS/meshcore-web.service" "$UNITS/meshcore-bridge.service" /usr/local/bin/meshcore-cli
    systemctl daemon-reload
    echo "Services removed. Programs: $OPT. Settings: $ETC. Data: /var/lib/$NAME. Delete them yourself if you want."
    exit 0
fi

mode=install
[ "${1:-}" = "--new-website-password" ] && mode=new-website-password
[ -n "${1:-}" ] && [ "$mode" = install ] && { echo "Unknown option: $1" >&2; exit 2; }

for file in api/MeshCore.Api web/MeshCore.Web bridge/MeshCore.Bridge service/configure-services.sh service/meshcore-api.service service/meshcore-web.service service/meshcore-bridge.service; do
    [ -f "$SRC/$file" ] || { echo "$file not found in $SRC. Run this script from the unpacked release folder." >&2; exit 1; }
done
if [ -f /var/lib/dpkg/info/$NAME.list ]; then
    echo "The .deb package is installed. Update it with the newer .deb instead (sudo apt install ./${NAME}_<version>.deb)." >&2
    exit 1
fi

# An update: stop them while their programs are replaced (the bridge is started again if it ran).
upgrade=false
bridge_was_running=false
if [ -f "$UNITS/meshcore-api.service" ]; then
    upgrade=true
    systemctl is-active --quiet meshcore-bridge.service 2>/dev/null && bridge_was_running=true
    systemctl stop meshcore-web.service meshcore-bridge.service meshcore-api.service 2>/dev/null || true
fi

for part in api web bridge; do
    rm -rf "${OPT:?}/$part"
    mkdir -p "$OPT/$part" "$ETC/$part"
    # Everything but the settings, which go to /etc (once: yours are kept on update).
    for item in "$SRC/$part"/*; do
        name=$(basename "$item")
        case "$name" in appsettings.json | appsettings.Local.json | data | data-sim) continue ;; esac
        cp -R "$item" "$OPT/$part/"
    done
    if [ ! -f "$ETC/$part/appsettings.json" ]; then
        cp "$SRC/$part/appsettings.json" "$ETC/$part/appsettings.json"
    else
        echo "Kept your $ETC/$part/appsettings.json."
    fi
done
chmod 755 "$OPT/api/MeshCore.Api" "$OPT/web/MeshCore.Web" "$OPT/bridge/MeshCore.Bridge"
cp "$SRC/meshcore-cli" "$OPT/meshcore-cli" && chmod 755 "$OPT/meshcore-cli"
ln -sf "$OPT/meshcore-cli" /usr/local/bin/meshcore-cli
cp "$SRC/service/configure-services.sh" "$OPT/configure-services.sh" && chmod 755 "$OPT/configure-services.sh"
chmod -R u=rwX,go=rX "$OPT"
chmod 755 "$OPT/api/MeshCore.Api" "$OPT/web/MeshCore.Web" "$OPT/bridge/MeshCore.Bridge" "$OPT/meshcore-cli" "$OPT/configure-services.sh"
cp "$SRC/service/meshcore-api.service" "$SRC/service/meshcore-web.service" "$SRC/service/meshcore-bridge.service" "$UNITS/"

# 1.x from the .tar.gz: the "meshcore" service running /opt/meshcore. Its data comes over on the first install.
set -- "$mode"
LEGACY=/opt/meshcore
if [ -f "$UNITS/meshcore.service" ] && [ -f "$LEGACY/MeshCore.Host" ]; then
    echo "Found MeshCore 1.x in $LEGACY: stopping and removing its service, then bringing its data over."
    systemctl disable --now meshcore.service 2>/dev/null || true
    rm -f "$UNITS/meshcore.service"
    systemctl daemon-reload
    set -- "$mode" --import-1x "$LEGACY/data" "$LEGACY/appsettings.json"
fi

if [ "$mode" = install ] && [ "$upgrade" = true ]; then
    shift
    set -- upgrade "$@"
fi
"$OPT/configure-services.sh" "$@"
# An update leaves them as they were; after one, both were stopped above: start them again.
[ "$upgrade" = true ] && systemctl start meshcore-api.service meshcore-web.service
[ "$bridge_was_running" = true ] && systemctl start meshcore-bridge.service

echo "Installed: meshcore-api and meshcore-web run now and at every boot."
echo "  Radio: $ETC/api/appsettings.json (MeshCore:Connection), then: sudo systemctl restart meshcore-api"
echo "  Website: http://localhost:5080    Status: systemctl status meshcore-api meshcore-web    Logs: journalctl -u meshcore-api -f"
