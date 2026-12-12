#!/bin/sh
# Starts MeshCore automatically when you log in to your Mac: two launchd LaunchAgents, meshcore-api and meshcore-web
# (no sudo needed). They run the programs where you unpacked them, so keep that folder.
#
#   ./service/install-macos-service.sh                          install, or update after unpacking a newer version here
#   ./service/install-macos-service.sh --radio 192.168.1.212:5000   also set the radio (or --radio simulator)
#   ./service/install-macos-service.sh --new-website-password   with a new website password for both
#   ./service/install-macos-service.sh --uninstall              stop both and remove the LaunchAgents (keeps the folder)
#
# Both run as you, so the website password is set up the same way as start-platform.sh does it: the API makes it and
# the website stores it, encrypted on both sides, through a pipe. It also removes the "downloaded from the internet"
# flag from the folder, so macOS lets the programs start. See docs/install-macos.md.
#
# Coming from 1.x with its LaunchAgent (meshcore-computer-client)? This stops and removes it and brings its data over
# (docs/UPGRADE-1X.md); the 1.x folder itself is left as it was.
set -eu

APP_DIR=$(cd "$(dirname "$0")/.." && pwd)
AGENTS="$HOME/Library/LaunchAgents"
DOMAIN="gui/$(id -u)"

uninstall() {
    for label in meshcore-web meshcore-api; do
        launchctl bootout "$DOMAIN/$label" 2>/dev/null || true
        # bootout can return while the program is still stopping ("operation now in progress"): wait for it to go.
        tries=0
        while launchctl print "$DOMAIN/$label" >/dev/null 2>&1 && [ $tries -lt 20 ]; do
            sleep 0.5; tries=$((tries + 1))
        done
        rm -f "$AGENTS/$label.plist"
    done
}

radio=""; new_password=false
while [ $# -gt 0 ]; do
    case "$1" in
        --uninstall) uninstall; echo "Removed. The programs and their data are still in $APP_DIR."; exit 0 ;;
        --radio) [ $# -ge 2 ] || { echo "--radio needs an address" >&2; exit 2; }; radio="$2"; shift ;;
        --new-website-password) new_password=true ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done

for file in api/MeshCore.Api web/MeshCore.Web; do
    [ -f "$APP_DIR/$file" ] || { echo "$file not found in $APP_DIR. Run this script from the unpacked release folder." >&2; exit 1; }
done
xattr -dr com.apple.quarantine "$APP_DIR" 2>/dev/null || true
chmod +x "$APP_DIR/api/MeshCore.Api" "$APP_DIR/web/MeshCore.Web"
[ -f "$APP_DIR/meshcore-cli" ] && chmod +x "$APP_DIR/meshcore-cli"

# Stop the old ones first (an update, or a new password: both need a restart).
uninstall

# 1.x: one LaunchAgent, meshcore-computer-client, running MeshCore.Host in its folder. Its data comes over once.
LEGACY_PLIST="$AGENTS/meshcore-computer-client.plist"
if [ -f "$LEGACY_PLIST" ]; then
    legacy_dir=$(/usr/libexec/PlistBuddy -c "Print :WorkingDirectory" "$LEGACY_PLIST" 2>/dev/null || true)
    echo "Found MeshCore 1.x (${legacy_dir:-unknown folder}): stopping and removing its LaunchAgent."
    launchctl bootout "$DOMAIN/meshcore-computer-client" 2>/dev/null || true
    rm -f "$LEGACY_PLIST"
    if [ -n "$legacy_dir" ] && [ -f "$legacy_dir/data/meshcore.db" ] && [ ! -f "$APP_DIR/api/data/meshcore.db" ]; then
        set -- --no-settings
        [ -z "$radio" ] && [ -f "$legacy_dir/appsettings.json" ] && set -- --settings "$legacy_dir/appsettings.json"
        import_exit=0
        (cd "$APP_DIR/api" && ./MeshCore.Api import-1x --from "$legacy_dir/data" --api-data "$APP_DIR/api/data" \
            --web-data "$APP_DIR/web/data" --api-settings "$APP_DIR/api/appsettings.json" "$@") || import_exit=$?
        case "$import_exit" in
            0 | 5) ;;
            *) echo "Importing the 1.x data didn't work (exit $import_exit). It is unchanged in $legacy_dir/data; see docs/UPGRADE-1X.md." >&2; exit 1 ;;
        esac
    fi
fi

if [ -n "$radio" ]; then
    # MeshCore:Connection in the API's settings (the first "Connection" value in the file).
    sed -i '' -E "1,/\"Connection\"[[:space:]]*:/ s|(\"Connection\"[[:space:]]*:[[:space:]]*)\"[^\"]*\"|\1\"$radio\"|" "$APP_DIR/api/appsettings.json"
    echo "Radio: $radio"
fi

# --status: 0 = a password it can use, 3 = none, 4 = one it can't use. Nothing secret is printed.
api() { (cd "$APP_DIR/api" && ./MeshCore.Api "$@"); }
web() { (cd "$APP_DIR/web" && ./MeshCore.Web "$@"); }
api_ok=0; web_ok=0
api website-password --status >/dev/null 2>&1 || api_ok=$?
web api-password --status >/dev/null 2>&1 || web_ok=$?
if [ "$new_password" = true ] || [ "$api_ok" != 0 ] || [ "$web_ok" != 0 ]; then
    api website-password --quiet | web api-password --stdin >/dev/null
    api_ok=0; web_ok=0
    api website-password --status >/dev/null 2>&1 || api_ok=$?
    web api-password --status >/dev/null 2>&1 || web_ok=$?
    if [ "$api_ok" != 0 ] || [ "$web_ok" != 0 ]; then
        echo "Setting up the website password didn't work (API: $api_ok, website: $web_ok). See docs/WEBSITE-PASSWORD.md." >&2
        exit 1
    fi
    echo "The website password is set up: both programs have it, encrypted. It isn't shown anywhere."
fi

mkdir -p "$AGENTS"
for part in api web; do
    label=meshcore-$part
    program=$( [ "$part" = api ] && echo MeshCore.Api || echo MeshCore.Web )
    mkdir -p "$APP_DIR/$part/data"
    cat > "$AGENTS/$label.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>$label</string>
    <key>ProgramArguments</key><array><string>$APP_DIR/$part/$program</string></array>
    <key>WorkingDirectory</key><string>$APP_DIR/$part</string>
    <key>EnvironmentVariables</key><dict>
        <key>DOTNET_ENVIRONMENT</key><string>Production</string>
        <key>MeshCore__ConsoleChat</key><string>false</string>
    </dict>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
    <key>ThrottleInterval</key><integer>10</integer>
    <key>StandardOutPath</key><string>/dev/null</string>
    <key>StandardErrorPath</key><string>$APP_DIR/$part/data/launchd-errors.log</string>
</dict>
</plist>
EOF
done
# The API first; the website waits for it by itself (its pages say so until the API answers).
launchctl bootstrap "$DOMAIN" "$AGENTS/meshcore-api.plist"
launchctl bootstrap "$DOMAIN" "$AGENTS/meshcore-web.plist"

echo "Installed: meshcore-api and meshcore-web run now and every time you log in. Open http://localhost:5080"
echo "Logs: $APP_DIR/api/data/logs and $APP_DIR/web/data/logs"
echo "After changing a settings file: launchctl kickstart -k $DOMAIN/meshcore-api (or meshcore-web)"
