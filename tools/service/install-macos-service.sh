#!/bin/sh
# Starts MeshCore automatically when you log in to your Mac: two launchd LaunchAgents, meshcore-api and meshcore-web
# (no sudo needed). They run the programs where you unpacked them, so keep that folder.
#
#   ./service/install-macos-service.sh                          install, or update after unpacking a newer version here
#   ./service/install-macos-service.sh --radio 192.168.1.212:5000   also set the radio (or --radio simulator)
#   ./service/install-macos-service.sh --new-website-password   with a new website password for both
#   ./service/install-macos-service.sh --uninstall              stop them and remove the LaunchAgents (keeps the folder)
#
# A radio bridge (docs/BRIDGE-PLAN.md), the radio on another computer than the API:
#   ./service/install-macos-service.sh --remote-bridge          the API's Mac: the radio comes through a bridge; turns
#                                                               the bridge endpoint on (HTTPS, port 5083) and shows a
#                                                               bridge password once, with the API's thumbprint
#   ./service/install-macos-service.sh --only bridge --api-url wss://<the API>:5083 --api-thumbprint <x> --radio <radio>
#                                                               the radio's Mac: the meshcore-bridge LaunchAgent alone;
#                                                               asks for that password (or reads it from a pipe)
#   ./service/install-macos-service.sh --only bridge --api-url wss://<host name>/bridge/v1/link --radio <radio>
#                                                               the same for an API in a cluster (docs/KUBERNETES.md):
#                                                               its certificate is trusted as a browser trusts it; for
#                                                               a cluster's own authority add
#                                                               --api-certificate-authority <PEM file>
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
    for label in "$@"; do
        launchctl bootout "$DOMAIN/$label" 2>/dev/null || true
        # bootout can return while the program is still stopping ("operation now in progress"): wait for it to go.
        tries=0
        while launchctl print "$DOMAIN/$label" >/dev/null 2>&1 && [ $tries -lt 20 ]; do
            sleep 0.5; tries=$((tries + 1))
        done
        rm -f "$AGENTS/$label.plist"
    done
}

radio=""; new_password=false; only=""; remote_bridge=false; new_bridge_password=false; api_url=""; api_thumbprint=""; api_authority=""
while [ $# -gt 0 ]; do
    case "$1" in
        --uninstall) uninstall meshcore-web meshcore-bridge meshcore-api; echo "Removed. The programs and their data are still in $APP_DIR."; exit 0 ;;
        --radio) [ $# -ge 2 ] || { echo "--radio needs an address" >&2; exit 2; }; radio="$2"; shift ;;
        --new-website-password) new_password=true ;;
        --only) [ "${2:-}" = bridge ] || { echo "--only takes bridge (the radio bridge alone)" >&2; exit 2; }; only=bridge; shift ;;
        --remote-bridge) remote_bridge=true ;;
        --new-bridge-password) remote_bridge=true; new_bridge_password=true ;;
        --api-url) [ $# -ge 2 ] || { echo "--api-url needs the API's address" >&2; exit 2; }; api_url="$2"; shift ;;
        --api-thumbprint) [ $# -ge 2 ] || { echo "--api-thumbprint needs the thumbprint" >&2; exit 2; }; api_thumbprint="$2"; shift ;;
        --api-certificate-authority) [ $# -ge 2 ] || { echo "--api-certificate-authority needs a PEM file" >&2; exit 2; }; api_authority="$2"; shift ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done
if [ "$only" = bridge ] && { [ "$remote_bridge" = true ] || [ "$new_password" = true ]; }; then
    echo "--only bridge installs the radio bridge alone: it takes --api-url, --api-thumbprint (or --api-certificate-authority) and --radio." >&2; exit 2
fi
if [ "$only" != bridge ] && { [ -n "$api_url" ] || [ -n "$api_thumbprint" ] || [ -n "$api_authority" ]; }; then
    echo "--api-url, --api-thumbprint and --api-certificate-authority are for the radio bridge: use them with --only bridge." >&2; exit 2
fi
if [ -n "$api_thumbprint" ] && [ -n "$api_authority" ]; then
    echo "Give --api-thumbprint (the API's own certificate) or --api-certificate-authority (a cluster's own authority), not both." >&2; exit 2
fi
if [ -n "$api_authority" ]; then
    [ -f "$api_authority" ] || { echo "--api-certificate-authority: $api_authority doesn't exist." >&2; exit 2; }
    api_authority="$(cd "$(dirname "$api_authority")" && pwd)/$(basename "$api_authority")" # the bridge runs from its own folder
fi
if [ "$remote_bridge" = true ] && [ -n "$radio" ]; then
    echo "With --remote-bridge the radio is set on the bridge's computer (--only bridge --radio ...), not here." >&2; exit 2
fi

if [ "$only" = bridge ]; then needed="bridge/MeshCore.Bridge"; else needed="api/MeshCore.Api web/MeshCore.Web"; fi
for file in $needed; do
    [ -f "$APP_DIR/$file" ] || { echo "$file not found in $APP_DIR. Run this script from the unpacked release folder." >&2; exit 1; }
done
xattr -dr com.apple.quarantine "$APP_DIR" 2>/dev/null || true
for file in api/MeshCore.Api web/MeshCore.Web bridge/MeshCore.Bridge meshcore-cli; do
    if [ -f "$APP_DIR/$file" ]; then chmod +x "$APP_DIR/$file"; fi
done

# A LaunchAgent for one program: label, folder, program.
write_agent() {
    mkdir -p "$AGENTS" "$APP_DIR/$2/data"
    cat > "$AGENTS/$1.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>$1</string>
    <key>ProgramArguments</key><array><string>$APP_DIR/$2/$3</string></array>
    <key>WorkingDirectory</key><string>$APP_DIR/$2</string>
    <key>EnvironmentVariables</key><dict>
        <key>DOTNET_ENVIRONMENT</key><string>Production</string>
        <key>MeshCore__ConsoleChat</key><string>false</string>
    </dict>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
    <key>ThrottleInterval</key><integer>10</integer>
    <key>StandardOutPath</key><string>/dev/null</string>
    <key>StandardErrorPath</key><string>$APP_DIR/$2/data/launchd-errors.log</string>
</dict>
</plist>
EOF
}

# ---- The radio bridge alone -----------------------------------------------------------------------------------------
# It only dials out to the API: the password (encrypted with this Mac's keys for it), the API's address and its
# certificate thumbprint go in bridge/appsettings.json; then its LaunchAgent.
if [ "$only" = bridge ]; then
    uninstall meshcore-bridge
    bridge() { (cd "$APP_DIR/bridge" && ./MeshCore.Bridge "$@"); }
    if [ -n "$radio" ]; then
        # Bridge:Radio:Connection (the first "Connection" value in the bridge's settings).
        sed -i '' -E "1,/\"Connection\"[[:space:]]*:/ s|(\"Connection\"[[:space:]]*:[[:space:]]*)\"[^\"]*\"|\1\"$radio\"|" "$APP_DIR/bridge/appsettings.json"
        echo "Radio: $radio"
    fi
    bridge_ok=0
    bridge api-password --status >/dev/null 2>&1 || bridge_ok=$?
    if [ "$bridge_ok" != 0 ] || [ -n "$api_url" ] || [ -n "$api_thumbprint" ] || [ -n "$api_authority" ]; then
        [ -n "$api_url" ] || { echo "--only bridge needs the API's address: --api-url wss://<the API computer>:5083 (and --api-thumbprint, both shown by the API computer's installer), or for an API in a cluster --api-url wss://<host name>/bridge/v1/link." >&2; exit 2; }
        set -- --api-url "$api_url"
        if [ -n "$api_thumbprint" ]; then
            set -- "$@" --thumbprint "$api_thumbprint"
        elif [ -n "$api_authority" ]; then
            # Next to the bridge, so it stays when the file it came from goes.
            cp "$api_authority" "$APP_DIR/bridge/api-authority.pem"
            set -- "$@" --certificate-authority "$APP_DIR/bridge/api-authority.pem"
        else
            # An address is the API's own certificate (a public one is for a name): it's pinned.
            host=$(printf '%s' "$api_url" | sed -E 's|^[a-z]+://||; s|[/?#].*||; s|:[0-9]+$||')
            case "$host" in
                *[!0-9.]* | '') case "$host" in \[*) echo "--api-url needs --api-thumbprint too: the API computer's installer showed it." >&2; exit 2 ;; esac ;;
                *) echo "--api-url needs --api-thumbprint too: the API computer's installer showed it. (An API in a cluster: its host name, wss://<host name>/bridge/v1/link, without a thumbprint.)" >&2; exit 2 ;;
            esac
            # A cluster's ingress: trusted as a browser trusts it (a public authority, and the host name).
            set -- "$@" --public-certificate
        fi
        # From a pipe, or asked for (hidden) in the terminal.
        [ -t 0 ] || set -- "$@" --stdin
        bridge api-password "$@" >/dev/null
        bridge api-password --status >/dev/null 2>&1 || { echo "Setting up the bridge password didn't work. See docs/BRIDGE-PLAN.md." >&2; exit 1; }
        echo "The bridge password is set up, encrypted. It isn't shown anywhere."
    fi
    write_agent meshcore-bridge bridge MeshCore.Bridge
    launchctl bootstrap "$DOMAIN" "$AGENTS/meshcore-bridge.plist"
    # Whether it reached the API: its status, once it has tried.
    tries=0
    until bridge --status >/dev/null 2>&1 || [ $tries -ge 30 ]; do sleep 1; tries=$((tries + 1)); done
    if ! bridge --status | sed 's/^/  /'; then :; fi
    bridge --status >/dev/null 2>&1 || echo "The bridge isn't linked to the API yet: the status above says why (Last error)." >&2
    echo "Installed: meshcore-bridge runs now and every time you log in. Logs: $APP_DIR/bridge/data/logs"
    echo "After changing bridge/appsettings.json: launchctl kickstart -k $DOMAIN/meshcore-bridge"
    exit 0
fi

# Stop the old ones first (an update, or a new password: both need a restart).
uninstall meshcore-web meshcore-api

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

# The radio through a bridge on another computer: the bridge endpoint on (HTTPS), and a bridge password, shown once with
# the API's certificate thumbprint, for the bridge's computer. Kept on update unless --new-bridge-password.
bridge_shown=""
if [ "$remote_bridge" = true ]; then
    bridge_ok=0
    api bridge-password --status >/dev/null 2>&1 || bridge_ok=$?
    if [ "$new_bridge_password" = true ] || [ "$bridge_ok" != 0 ]; then
        bridge_shown=$(api bridge-password --endpoint https://0.0.0.0:5083)
    else
        echo "The bridge password is unchanged (it isn't shown again). For a new one: --new-bridge-password."
    fi
fi

write_agent meshcore-api api MeshCore.Api
write_agent meshcore-web web MeshCore.Web
# The API first; the website waits for it by itself (its pages say so until the API answers).
launchctl bootstrap "$DOMAIN" "$AGENTS/meshcore-api.plist"
launchctl bootstrap "$DOMAIN" "$AGENTS/meshcore-web.plist"

echo "Installed: meshcore-api and meshcore-web run now and every time you log in. Open http://localhost:5080"
echo "Logs: $APP_DIR/api/data/logs and $APP_DIR/web/data/logs"
echo "After changing a settings file: launchctl kickstart -k $DOMAIN/meshcore-api (or meshcore-web)"
if [ -n "$bridge_shown" ]; then
    echo
    echo "$bridge_shown"
    echo
    echo "On the bridge's Mac: ./service/install-macos-service.sh --only bridge --api-url wss://<this Mac's address>:5083 --api-thumbprint <the thumbprint above> --radio <the radio>"
fi
