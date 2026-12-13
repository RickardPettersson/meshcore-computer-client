#!/usr/bin/env bash
# Starts the whole MeshCore platform on this computer (Linux or macOS): MeshCore.Api (the radio and the data), then
# MeshCore.Web (the website), both in this terminal. Ctrl+C stops both. The same as start-platform.ps1 on Windows.
# With --bridge also MeshCore.Bridge, the radio bridge, between the radio and the API (all three on this computer).
#
# Works in two places:
#   - the unpacked release folder (api/MeshCore.Api and web/MeshCore.Web; no .NET install needed);
#   - the source repository (src/MeshCore.Api and src/MeshCore.Web; needs the .NET 10 SDK, builds them first).
#
# Ports: the website listens on 5080 (HTTP) and 5443 (HTTPS), the API on 127.0.0.1:5081 and 127.0.0.1:5082 (this
# computer only), and with --bridge on 127.0.0.1:5083 for the bridge. They must be free: stop MeshCore 1.x first if
# it runs here, or use --port-offset. --this-computer-only keeps the website on this computer too (HTTP, 127.0.0.1).
#
# The website reaches the API with the website password. If either program has none it can use, this script sets one
# up before starting them: the API makes it and the website stores it, both encrypted in their settings. The password
# is never shown, never on a command line and never written to disk unencrypted. --new-website-password makes a new
# one. With --bridge the bridge password is set up the same way, from the API to the bridge (--new-bridge-password
# makes a new one). See docs/WEBSITE-PASSWORD.md and docs/RUN-LOCAL.md.
#
#   ./start-platform.sh                              # the radio set in the API's appsettings.json
#   ./start-platform.sh --radio 192.168.1.212:5000   # a WiFi companion; or --radio /dev/ttyUSB0 for USB
#   ./start-platform.sh --simulator                  # no radio needed; keeps its data apart (data-sim)
#   ./start-platform.sh --simulator --port-offset 10000   # ports 15080, 15443, 15081, 15082: next to a running 1.x
#   ./start-platform.sh --new-website-password       # a new website password for both programs, then start them
#   ./start-platform.sh --simulator --bridge         # all three programs: the bridge holds the (simulated) radio
#
# Written for bash 3.2 (macOS) and newer.
set -u

usage() {
    sed -n '2,27p' "$0" | sed 's/^# \{0,1\}//'
    echo
    echo "Options: --simulator  --radio <address>  --bridge  --port-offset <n>  --this-computer-only"
    echo "         --new-website-password  --new-bridge-password  --no-browser  --help"
}

simulator=0; radio=""; offset=0; new_password=0; browser=1; bridge=0; new_bridge_password=0; local_only=0
while [ $# -gt 0 ]; do
    case "$1" in
        --simulator) simulator=1 ;;
        --radio) [ $# -ge 2 ] || { echo "--radio needs an address" >&2; exit 2; }; radio="$2"; shift ;;
        --radio=*) radio="${1#--radio=}" ;;
        --port-offset) [ $# -ge 2 ] || { echo "--port-offset needs a number" >&2; exit 2; }; offset="$2"; shift ;;
        --port-offset=*) offset="${1#--port-offset=}" ;;
        --new-website-password) new_password=1 ;;
        --bridge) bridge=1 ;;
        --new-bridge-password) new_bridge_password=1 ;;
        --this-computer-only) local_only=1 ;;
        --no-browser) browser=0 ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Unknown option: $1 (see --help)" >&2; exit 2 ;;
    esac
    shift
done
case "$offset" in ''|*[!0-9]*) echo "--port-offset must be a number from 0 to 60000" >&2; exit 2 ;; esac
[ "$offset" -le 60000 ] || { echo "--port-offset must be a number from 0 to 60000" >&2; exit 2; }
if [ "$simulator" = 1 ] && [ -n "$radio" ]; then echo "Use either --simulator or --radio, not both." >&2; exit 2; fi
if [ "$new_bridge_password" = 1 ] && [ "$bridge" = 0 ]; then echo "--new-bridge-password goes with --bridge." >&2; exit 2; fi
command -v curl >/dev/null 2>&1 || { echo "This script needs curl (to see when the programs are up)." >&2; exit 1; }

web_port=$((5080 + offset)); https_port=$((5443 + offset)); local_port=$((5081 + offset)); internal_port=$((5082 + offset))
bridge_port=$((5083 + offset))
api_health="http://127.0.0.1:$local_port/healthz"
site_url="http://localhost:$web_port/"

# ---- Where are we: a release folder or the source repository? ---------------------------------------------------
root="$(cd "$(dirname "$0")" && pwd)"
if [ -x "$root/api/MeshCore.Api" ] && [ -x "$root/web/MeshCore.Web" ]; then
    mode=release
    api_dir="$root/api"; web_dir="$root/web"
    api_exec() { exec "$root/api/MeshCore.Api" "$@"; }
    web_exec() { exec "$root/web/MeshCore.Web" "$@"; }
    if [ "$bridge" = 1 ] && [ ! -x "$root/bridge/MeshCore.Bridge" ]; then
        echo "This release has no radio bridge (bridge/MeshCore.Bridge). Use a newer release, or run from the source repository." >&2
        exit 1
    fi
    bridge_dir="$root/bridge"
    bridge_exec() { exec "$root/bridge/MeshCore.Bridge" "$@"; }
elif [ -f "$root/src/MeshCore.Api/MeshCore.Api.csproj" ]; then
    mode=source
    command -v dotnet >/dev/null 2>&1 || {
        echo "Running from source needs the .NET 10 SDK (https://dotnet.microsoft.com/download). Or use a release, which needs nothing installed." >&2
        exit 1
    }
    projects="src/MeshCore.Api src/MeshCore.Web"
    [ "$bridge" = 1 ] && projects="$projects src/MeshCore.Bridge"
    echo "==> Building $(echo "$projects" | sed 's|src/||g; s| |, |g')"
    for project in $projects; do
        if ! output="$(dotnet build "$root/$project" --nologo -v q 2>&1)"; then
            echo "$output"; echo "Build of $project failed." >&2; exit 1
        fi
    done
    api_dir="$root"; web_dir="$root"
    api_exec() { exec dotnet run --no-build --project "$root/src/MeshCore.Api" -- "$@"; }
    web_exec() { exec dotnet run --no-build --project "$root/src/MeshCore.Web" -- "$@"; }
    bridge_dir="$root"
    bridge_exec() { exec dotnet run --no-build --project "$root/src/MeshCore.Bridge" -- "$@"; }
elif [ -f "$root/api/MeshCore.Api" ]; then
    echo "The programs aren't executable. Unpack the .tar.gz with tar (it keeps the executable bit), or run: chmod +x api/MeshCore.Api web/MeshCore.Web" >&2
    exit 1
else
    echo "Can't find the programs. Run this script from the unpacked release folder (with api/ and web/) or from the repository root." >&2
    exit 1
fi

# ---- Settings for this run --------------------------------------------------------------------------------------
api_args=("--MeshCore:ConsoleChat=false") # one terminal, two programs
web_args=()
bridge_args=()
# Simulated messages are kept apart from real ones, also through a bridge.
if [ "$simulator" = 1 ]; then api_args+=("--MeshCore:DataDirectory=data-sim"); fi
if [ "$bridge" = 1 ]; then
    # The API takes the radio from the bridge, on this computer only; the bridge holds the radio.
    api_args+=("--MeshCore:Connection=bridge" "--Kestrel:Endpoints:Bridge:Url=http://127.0.0.1:$bridge_port")
    bridge_args+=("--Bridge:ApiUrl=ws://127.0.0.1:$bridge_port")
    if [ "$simulator" = 1 ]; then bridge_args+=("--Bridge:Radio:Connection=simulator"); fi
    if [ -n "$radio" ]; then bridge_args+=("--Bridge:Radio:Connection=$radio"); fi
else
    if [ "$simulator" = 1 ]; then api_args+=("--MeshCore:Connection=simulator"); fi
    if [ -n "$radio" ]; then api_args+=("--MeshCore:Connection=$radio"); fi
fi
web_address=0.0.0.0
[ "$local_only" = 1 ] && web_address=127.0.0.1
if [ "$offset" != 0 ]; then
    api_args+=("--Kestrel:Endpoints:Local:Url=http://127.0.0.1:$local_port" "--Kestrel:Endpoints:Internal:Url=http://127.0.0.1:$internal_port")
    web_args+=("--Web:Https:Port=$https_port" "--Web:ApiBaseUrl=http://127.0.0.1:$internal_port")
fi
if [ "$offset" != 0 ] || [ "$local_only" = 1 ]; then web_args+=("--Kestrel:Endpoints:Web:Url=http://$web_address:$web_port"); fi
if [ "$local_only" = 1 ]; then web_args+=("--Web:Https:Enabled=false"); fi # its HTTPS is for other devices, on all addresses
# bash 3.2 with "set -u" calls an empty array unset: expand through these.
# Each runs the program in a subshell that becomes the program (exec), so a background one's $! is the program itself.
api_run() { (cd "$api_dir" && api_exec "$@" ${api_args[@]+"${api_args[@]}"}); }
web_run() { (cd "$web_dir" && web_exec "$@" ${web_args[@]+"${web_args[@]}"}); }
bridge_run() { (cd "$bridge_dir" && bridge_exec "$@" ${bridge_args[@]+"${bridge_args[@]}"}); }

# ---- The ports must be free ---------------------------------------------------------------------------------------
busy=""
entries="$local_port:API|$internal_port:API (website link)|$web_port:website"
[ "$local_only" = 1 ] || entries="$entries|$https_port:website HTTPS"
[ "$bridge" = 1 ] && entries="$entries|$bridge_port:API (bridge link)"
IFS='|'; set -- $entries; unset IFS
for entry in "$@"; do
    port="${entry%%:*}"
    if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then busy="$busy, $port (${entry#*:})"; fi
done
if [ -n "$busy" ]; then
    echo "Ports already in use: ${busy#, }. Is MeshCore already running here (1.x, a service, or another terminal)? Stop it first, or use --port-offset." >&2
    exit 1
fi

# Any HTTP answer counts (the website answers HTTP with a redirect to HTTPS).
http_up() { [ "$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "$1" 2>/dev/null)" != "000" ]; }

# ---- The website password ------------------------------------------------------------------------------------------
# A program's password command with --status: 0 = it has one it can use, 3 = none, 4 = one it can't use (for example
# encrypted with another data folder's keys, after switching --simulator on or off). The settings for this run go
# along, so the API checks with the same data folder it will use. Nothing secret is printed.
status_message=""
api_status() {
    local out code
    out="$(api_run website-password --status 2>&1)"; code=$?
    status_message="$(printf '%s\n' "$out" | grep -v '^[[:space:]]*$' | tail -n 1)"; return $code
}
web_status() {
    local out code
    out="$(web_run api-password --status 2>&1)"; code=$?
    status_message="$(printf '%s\n' "$out" | grep -v '^[[:space:]]*$' | tail -n 1)"; return $code
}

check_both() {
    api_status; api_code=$?; api_message="$status_message"
    web_status; web_code=$?; web_message="$status_message"
}

check_both
if [ "$new_password" = 1 ] || [ "$api_code" != 0 ] || [ "$web_code" != 0 ]; then
    if [ "$new_password" = 1 ]; then why="--new-website-password"; else
        why=""
        [ "$api_code" != 0 ] && why="API: $api_message"
        [ "$web_code" != 0 ] && why="${why:+$why; }website: $web_message"
    fi
    echo "==> Setting up the website password ($why)"
    # The API makes the password and prints only it; the website reads the last line (from source, dotnet run prints a
    # line of its own first). It goes from one program to the other through this pipe only.
    api_run website-password --quiet | web_run api-password --stdin >/dev/null
    check_both
    if [ "$api_code" != 0 ] || [ "$web_code" != 0 ]; then
        echo "Setting up the website password didn't work (API: $api_message Website: $web_message) See docs/WEBSITE-PASSWORD.md to do it by hand." >&2
        exit 1
    fi
    echo "    Done: both programs have it, encrypted. It isn't shown anywhere."
fi

if [ "$bridge" = 1 ]; then
    api_bridge_status() {
        local out code
        out="$(api_run bridge-password --status 2>&1)"; code=$?
        status_message="$(printf '%s\n' "$out" | grep -v '^[[:space:]]*$' | tail -n 1)"; return $code
    }
    bridge_status() {
        local out code
        out="$(bridge_run api-password --status 2>&1)"; code=$?
        status_message="$(printf '%s\n' "$out" | grep -v '^[[:space:]]*$' | tail -n 1)"; return $code
    }
    check_bridge() {
        api_bridge_status; api_code=$?; api_message="$status_message"
        bridge_status; bridge_code=$?; bridge_message="$status_message"
    }
    check_bridge
    if [ "$new_bridge_password" = 1 ] || [ "$api_code" != 0 ] || [ "$bridge_code" != 0 ]; then
        if [ "$new_bridge_password" = 1 ]; then why="--new-bridge-password"; else
            why=""
            [ "$api_code" != 0 ] && why="API: $api_message"
            [ "$bridge_code" != 0 ] && why="${why:+$why; }bridge: $bridge_message"
        fi
        echo "==> Setting up the bridge password ($why)"
        # The same way as the website password: made by the API, stored by the bridge, through this pipe only.
        api_run bridge-password --quiet | bridge_run api-password --stdin >/dev/null
        check_bridge
        if [ "$api_code" != 0 ] || [ "$bridge_code" != 0 ]; then
            echo "Setting up the bridge password didn't work (API: $api_message Bridge: $bridge_message) See docs/BRIDGE-PLAN.md to do it by hand." >&2
            exit 1
        fi
        echo "    Done: the API and the bridge have it, encrypted. It isn't shown anywhere."
    fi
fi

# ---- Start both -----------------------------------------------------------------------------------------------------
api_pid=""; web_pid=""; bridge_pid=""
stop_all() {
    trap - INT TERM EXIT
    for pid in $web_pid $bridge_pid $api_pid; do
        command -v pkill >/dev/null 2>&1 && pkill -TERM -P "$pid" 2>/dev/null # from source: dotnet run's child
        kill "$pid" 2>/dev/null
    done
    # They stop cleanly on SIGTERM; give them a moment, then make sure.
    for _ in 1 2 3 4 5 6 7 8 9 10; do
        alive=0
        for pid in $web_pid $bridge_pid $api_pid; do kill -0 "$pid" 2>/dev/null && alive=1; done
        [ "$alive" = 0 ] && return
        sleep 1
    done
    for pid in $web_pid $bridge_pid $api_pid; do kill -9 "$pid" 2>/dev/null; done
}
trap 'echo; echo "Stopping."; stop_all; exit 130' INT TERM
trap stop_all EXIT

wait_http() { # url seconds pid
    local i=0
    while [ "$i" -lt "$2" ]; do
        http_up "$1" && return 0
        kill -0 "$3" 2>/dev/null || return 1
        sleep 1; i=$((i + 1))
    done
    return 1
}

if [ "$simulator" = 1 ]; then what="the simulator"; elif [ -n "$radio" ]; then what="the radio at $radio"; else what="the radio in its settings"; fi
if [ "$bridge" = 1 ]; then
    if [ "$simulator" = 1 ] || [ -n "$radio" ]; then what="$what, through the radio bridge"; else what="through the radio bridge, with the radio in the bridge's settings"; fi
fi
echo "==> Starting MeshCore.Api ($mode, $what)"
(cd "$api_dir" && api_exec ${api_args[@]+"${api_args[@]}"}) </dev/null &
api_pid=$!
if ! wait_http "$api_health" 90 "$api_pid"; then
    echo "MeshCore.Api didn't answer on $api_health within 90 seconds. The output above says why." >&2
    exit 1
fi
state="$(curl -s --max-time 5 "$api_health" | sed -n 's/.*"state":"\([^"]*\)".*/\1/p')"
echo "    API is up. Radio: ${state:-unknown}"

if [ "$bridge" = 1 ]; then
    echo "==> Starting MeshCore.Bridge"
    (cd "$bridge_dir" && bridge_exec ${bridge_args[@]+"${bridge_args[@]}"}) </dev/null &
    bridge_pid=$!
    linked=0
    for _ in $(seq 1 60); do
        if curl -s --max-time 3 "$api_health" | grep -q '"bridge":"Linked"'; then linked=1; break; fi
        kill -0 "$bridge_pid" 2>/dev/null || break
        sleep 1
    done
    if [ "$linked" != 1 ]; then
        echo "MeshCore.Bridge didn't link to the API within 60 seconds. The output above says why." >&2
        exit 1
    fi
    sleep 2 # the radio opens through the bridge just after the link
    state="$(curl -s --max-time 5 "$api_health" | sed -n 's/.*"state":"\([^"]*\)".*/\1/p')"
    echo "    Bridge is linked. Radio: ${state:-unknown}"
fi

echo "==> Starting MeshCore.Web"
(cd "$web_dir" && web_exec ${web_args[@]+"${web_args[@]}"}) </dev/null &
web_pid=$!
if ! wait_http "$site_url" 60 "$web_pid"; then
    echo "MeshCore.Web didn't answer on $site_url within 60 seconds. The output above says why." >&2
    exit 1
fi
if [ "$local_only" = 1 ]; then
    echo "    Website is up: $site_url (this computer only)"
else
    echo "    Website is up: $site_url (and https://localhost:$https_port/; other devices use this computer's address)"
fi
if [ "$browser" = 1 ]; then
    if command -v open >/dev/null 2>&1 && [ "$(uname -s)" = Darwin ]; then open "$site_url" >/dev/null 2>&1 &
    elif command -v xdg-open >/dev/null 2>&1; then xdg-open "$site_url" >/dev/null 2>&1 &
    fi
fi

echo
if [ "$bridge" = 1 ]; then echo "All three programs run in this terminal. Press Ctrl+C to stop them."; else echo "Both programs run in this terminal. Press Ctrl+C to stop them."; fi
running() { kill -0 "$api_pid" 2>/dev/null && kill -0 "$web_pid" 2>/dev/null && { [ -z "$bridge_pid" ] || kill -0 "$bridge_pid" 2>/dev/null; }; }
while running; do sleep 1; done
if ! kill -0 "$api_pid" 2>/dev/null; then echo "MeshCore.Api stopped, so the platform is stopping."
elif ! kill -0 "$web_pid" 2>/dev/null; then echo "MeshCore.Web stopped, so the platform is stopping."
else echo "MeshCore.Bridge stopped, so the platform is stopping."; fi
exit 1
