#!/bin/sh
# Sets up the two services after their files are in place, for the .deb (postinst) and for
# service/install-linux-service.sh (the .tar.gz). Run as root:
#
#   configure-services.sh install                  first install: accounts, folders, website password, enable and start
#   configure-services.sh upgrade                  the same, but restart the services only if they were running
#   configure-services.sh new-website-password     a new website password for both, then restart them
#
#   configure-services.sh website-password [...]   two computers, on the API's: a new website password, shown once (with
#                                                  the API's certificate thumbprint over HTTPS); restarts meshcore-api
#   configure-services.sh api-password [...]       two computers, on the website's: asks for that password (or --stdin;
#                                                  also --thumbprint <x>, --check); restarts meshcore-web
#
#   configure-services.sh bridge-password [...]    a radio bridge, on the API's computer: turns the bridge endpoint on
#                                                  (https://0.0.0.0:5083, or --endpoint <url>), takes the radio through
#                                                  the bridge, makes a new bridge password and shows it once with the
#                                                  API's certificate thumbprint; restarts meshcore-api
#   configure-services.sh bridge-api-password [...]  on the bridge's computer: asks for that password (or --stdin), with
#                                                  --api-url wss://<the API>:5083 --thumbprint <x> (also --check); then
#                                                  turns meshcore-bridge on and (re)starts it. An API in a cluster:
#                                                  --api-url wss://<host name>/bridge/v1/link --public-certificate, or
#                                                  --certificate-authority <PEM file meshcore-bridge can read>
#
#   configure-services.sh migrate-database --to <Sqlite|MySql> [--connection "..."] [--password-stdin] [...]
#                                                  the API's data to another database (docs/DATABASE.md): stops
#                                                  meshcore-api, copies and checks as its user, points it at the copy
#                                                  (the password encrypted with its keys), starts it again. A password
#                                                  is asked for, hidden, unless it comes on standard input. Other
#                                                  options as MeshCore.Api migrate-database (--force, --dry-run, --from)
#
#   ... install --import-1x <1.x data folder> [<1.x appsettings.json>]
#                                                  first, bring a 1.x install's data over (S-21): the database and users to
#                                                  the API, the certificate authority phones trust to the website, the radio
#                                                  setting. Done only while the API has no database yet.
#
# Layout: programs in /opt/meshcore-computer-client/{api,web,bridge}, settings in /etc/meshcore-computer-client/
# {api,web,bridge}, data in /var/lib/meshcore-computer-client/{api,web,bridge}. Each service runs as its own system
# user: meshcore-api, meshcore-web and meshcore-bridge. The bridge stays off until bridge-api-password sets it up.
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
case "$mode" in install|upgrade|new-website-password|website-password|api-password|bridge-password|bridge-api-password|migrate-database) ;; *) echo "usage: $0 install|upgrade|new-website-password [--import-1x <1.x data folder> [<1.x appsettings.json>]] | website-password | api-password [--stdin] [--thumbprint <x>] [--check] | bridge-password [--endpoint <url>] | bridge-api-password [--stdin] --api-url <wss://the API:5083> --thumbprint <x> | --public-certificate | --certificate-authority <PEM file> [--check] | migrate-database --to <Sqlite|MySql> [--connection \"...\"] [--password-stdin] [--force] [--dry-run]" >&2; exit 2 ;; esac
import_from=""; import_settings=""
if [ "${2:-}" = "--import-1x" ]; then
    import_from=${3:?--import-1x needs the 1.x data folder}
    import_settings=${4:-}
fi
[ "$(id -u)" -eq 0 ] || { echo "Run this as root (sudo)." >&2; exit 1; }

# The programs that are here: the bridge came with 2.2 (a package without it sets up the other two).
parts="api web"
[ -x "$OPT/bridge/MeshCore.Bridge" ] && parts="api web bridge"

# ---- Accounts ----------------------------------------------------------------------------------------------------
for part in $parts; do
    user=meshcore-$part
    if ! getent passwd "$user" >/dev/null 2>&1; then
        useradd --system --user-group --home-dir "$VAR/$part" --no-create-home --shell /usr/sbin/nologin "$user"
    fi
done
# USB radios: members of dialout may open serial ports. Only the API and the bridge talk to the radio.
if getent group dialout >/dev/null 2>&1; then
    usermod -aG dialout meshcore-api
    case "$parts" in *bridge*) usermod -aG dialout meshcore-bridge ;; esac
fi

# ---- Folders -----------------------------------------------------------------------------------------------------
if [ ! -d "$VAR" ]; then
    mkdir -p "$VAR"
    chmod 755 "$VAR"
else
    chmod a+x "$VAR" # the services only pass through it (1.x kept its data here: its files keep their own modes)
fi
for part in $parts; do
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

# 1.x ran as one service, meshcore-computer-client; it would hold the radio and the ports. During a .deb upgrade it is
# still running while its unit file is already gone, so stop it by name.
if [ -d /run/systemd/system ]; then
    systemctl stop meshcore-computer-client.service 2>/dev/null || true
    systemctl disable meshcore-computer-client.service 2>/dev/null || true
    rm -f /etc/systemd/system/multi-user.target.wants/meshcore-computer-client.service
fi

# ---- 1.x data (S-21) -----------------------------------------------------------------------------------------------
if [ -n "$import_from" ] && [ ! -f "$VAR/api/meshcore.db" ]; then
    if [ -f "$import_from/meshcore.db" ]; then
        set -- --no-settings
        [ -n "$import_settings" ] && [ -f "$import_settings" ] && set -- --settings "$import_settings" --api-settings "$ETC/api/appsettings.json"
        # As root: the 1.x files belong to its own user, and on Linux its keys aren't encrypted. Exit 5: all but the
        # certificate authority (phones then need the new one once).
        import_exit=0
        (cd "$ETC/api" && env DOTNET_ENVIRONMENT=Production DOTNET_BUNDLE_EXTRACT_BASE_DIR="$VAR/api/.net" \
            "$OPT/api/MeshCore.Api" import-1x --from "$import_from" --api-data "$VAR/api" --web-data "$VAR/web" "$@") || import_exit=$?
        case "$import_exit" in
            0 | 5) ;;
            *) echo "Importing the 1.x data from $import_from didn't work (exit $import_exit). It is unchanged; see docs/UPGRADE-1X.md." >&2; exit 1 ;;
        esac
        chown -R meshcore-api:meshcore-api "$VAR/api"
        chown -R meshcore-web:meshcore-web "$VAR/web"
        chown "root:meshcore-api" "$ETC/api/appsettings.json"
        chmod 640 "$ETC/api/appsettings.json"
        # Out of the way, kept: the 1.x files that were next to the new folders.
        if [ "$import_from" = "$VAR" ]; then
            mkdir -p "$VAR/1.x"
            for old in meshcore.db meshcore.db-wal meshcore.db-shm appsettings.auth.json keys https logs; do
                [ -e "$VAR/$old" ] && mv "$VAR/$old" "$VAR/1.x/"
            done
            chmod 700 "$VAR/1.x"
            echo "The 1.x data is kept in $VAR/1.x. Delete it once 2.0 works."
        fi
    else
        echo "No 1.x data in $import_from: nothing to import."
    fi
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
as_bridge() {
    (cd "$ETC/bridge" && runuser -u meshcore-bridge -- env HOME="$VAR/bridge" DOTNET_ENVIRONMENT=Production \
        DOTNET_BUNDLE_EXTRACT_BASE_DIR="$VAR/bridge/.net" "$OPT/bridge/MeshCore.Bridge" "$@" "--Bridge:DataDirectory=$VAR/bridge")
}

# The database (Phase 12): the copy runs as the API's user, so it reads the API's database with the API's keys and
# encrypts the new password with them (the running service can't write its settings). The API is stopped for the copy
# and started again afterwards if it was running: on the copy, or on its old database when the copy didn't work.
if [ "$mode" = migrate-database ]; then
    shift
    target_pw=""; from_pw=""; asked=0
    case " $* " in *" --password-stdin "* | *" --from-password-stdin "*)
        if [ -t 0 ]; then # asked for here, hidden; then handed on through a pipe, never on a command line
            asked=1
            ask_hidden() {
                printf '%s' "$1" >&2
                stty -echo 2>/dev/null || true
                IFS= read -r answer || answer=""
                stty echo 2>/dev/null || true
                printf '\n' >&2
            }
            case " $* " in *" --password-stdin "*) ask_hidden "The new database's password: "; target_pw=$answer ;; esac
            case " $* " in *" --from-password-stdin "*) ask_hidden "The database's password to copy from: "; from_pw=$answer ;; esac
            answer=""
        fi ;;
    esac
    was_running=0
    if [ -d /run/systemd/system ] && systemctl is-active --quiet meshcore-api.service; then
        was_running=1
        echo "Stopping meshcore-api for the copy."
        systemctl stop meshcore-api.service
    fi
    copy_exit=0
    if [ "$asked" = 1 ]; then
        { case " $* " in *" --password-stdin "*) printf '%s\n' "$target_pw" ;; esac
          case " $* " in *" --from-password-stdin "*) printf '%s\n' "$from_pw" ;; esac; } \
            | as_api migrate-database "$@" --switch --settings "$ETC/api/appsettings.Local.json" || copy_exit=$?
    else
        as_api migrate-database "$@" --switch --settings "$ETC/api/appsettings.Local.json" || copy_exit=$?
    fi
    target_pw=""; from_pw=""
    if [ -f "$ETC/api/appsettings.Local.json" ]; then
        chown meshcore-api:meshcore-api "$ETC/api/appsettings.Local.json"
        chmod 600 "$ETC/api/appsettings.Local.json"
    fi
    if [ "$was_running" = 1 ]; then
        systemctl start meshcore-api.service
        echo "Started meshcore-api again."
    fi
    if [ "$copy_exit" != 0 ]; then
        echo "The copy didn't finish (exit $copy_exit): the API keeps its database. See docs/DATABASE.md." >&2
    fi
    exit "$copy_exit"
fi

# The radio bridge, one side at a time, each as its service's user (docs/BRIDGE-PLAN.md).
if [ "$mode" = bridge-password ] || [ "$mode" = bridge-api-password ]; then
    shift
    if [ "$mode" = bridge-password ]; then
        part=api
        # The endpoint on the network (HTTPS) unless one is given; the last --endpoint counts.
        as_api bridge-password --file "$ETC/api/appsettings.Local.json" --endpoint https://0.0.0.0:5083 "$@"
    else
        part=bridge
        [ -x "$OPT/bridge/MeshCore.Bridge" ] || { echo "This install has no radio bridge ($OPT/bridge). Install a newer package." >&2; exit 1; }
        as_bridge api-password --file "$ETC/bridge/appsettings.Local.json" "$@"
    fi
    chown "meshcore-$part:meshcore-$part" "$ETC/$part/appsettings.Local.json"
    chmod 600 "$ETC/$part/appsettings.Local.json"
    if [ -d /run/systemd/system ]; then
        if [ "$part" = bridge ]; then
            systemctl enable meshcore-bridge.service
            systemctl restart meshcore-bridge.service
        else
            systemctl try-restart meshcore-api.service
        fi
    fi
    exit 0
fi

# Two computers: one side at a time, each as its service's user (docs/SETUP.md, "Two computers").
if [ "$mode" = website-password ] || [ "$mode" = api-password ]; then
    shift
    if [ "$mode" = website-password ]; then
        part=api
        as_api website-password --file "$ETC/api/appsettings.Local.json" "$@"
    else
        part=web
        as_web api-password --file "$ETC/web/appsettings.Local.json" "$@"
    fi
    chown "meshcore-$part:meshcore-$part" "$ETC/$part/appsettings.Local.json"
    chmod 600 "$ETC/$part/appsettings.Local.json"
    if [ -d /run/systemd/system ]; then
        systemctl try-restart "meshcore-$part.service"
    fi
    exit 0
fi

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
        # turned off (and the bridge, unless you set it up).
        systemctl try-restart meshcore-api.service meshcore-web.service
        case "$parts" in *bridge*) systemctl try-restart meshcore-bridge.service ;; esac
        ;;
    new-website-password)
        systemctl try-restart meshcore-api.service meshcore-web.service
        ;;
esac
