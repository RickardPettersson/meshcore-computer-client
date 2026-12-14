# Install on Linux

For 64-bit Linux on a PC (Intel/AMD) or ARM, e.g. a Raspberry Pi 3/4/5 with a **64-bit** OS. No .NET install needed.
Other systems: [Windows](install-windows.md), [macOS](install-macos.md).

MeshCore is two programs: **MeshCore.Api** (the radio, the data and the REST API, on this computer only) and **MeshCore.Web**
(the website for browsers and phones). Installed, they run as two systemd services, **meshcore-api** and **meshcore-web**.
A third, **meshcore-bridge** (the radio bridge), is installed too but stays off: it's only for a radio on another
computer than the API, see [Radio bridge](SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api).

- **Ubuntu, Debian, Linux Mint, Raspberry Pi OS:** use the [.deb package](#ubuntu-debian-raspberry-pi-os-deb). It installs both
  services, and updates like any other package.
- **Other Linux:** use the [.tar.gz](#other-linux-targz).

Which CPU? `uname -m` says `x86_64` (PC: `amd64` / `linux-x64`) or `aarch64` (ARM: `arm64` / `linux-arm64`). If it says `armv7l`,
you have a 32-bit OS, which isn't supported; install the 64-bit Raspberry Pi OS.

## Ubuntu, Debian, Raspberry Pi OS (.deb)

### Install

Download the `.deb` for your CPU from the [Releases page](https://github.com/RickardPettersson/meshcore-computer-client/releases), then:

```bash
sudo apt install ./meshcore-computer-client_<version>_arm64.deb    # or _amd64.deb on a PC
```

The package does the following:
- installs both programs in `/opt/meshcore-computer-client`, and puts `meshcore-cli` on the PATH;
- creates two unprivileged system users, `meshcore-api` (which may use USB serial ports: group `dialout`) and `meshcore-web`;
- sets up the website password between the two, encrypted on both sides, each by its own user (you never see or type it);
- starts **meshcore-api** and **meshcore-web**. Both start at boot, the website after the API, and both restart if they stop.

### Set your radio

```bash
sudo nano /etc/meshcore-computer-client/api/appsettings.json     # MeshCore:Connection, e.g. 192.168.1.212:5000 or /dev/ttyACM0
sudo systemctl restart meshcore-api
```

Then open **http://localhost:5080**, or **http://&lt;this computer's IP&gt;:5080** from another device, and continue with
[first steps](SETUP.md#first-steps). The other settings are in the [setup guide](SETUP.md#settings). The website's own settings
(ports, HTTPS) are in `/etc/meshcore-computer-client/web/appsettings.json`; restart `meshcore-web` after changing them.

### Every day

| What | How |
|---|---|
| Status | `systemctl status meshcore-api meshcore-web` |
| Logs | `journalctl -u meshcore-api -f` (or `-u meshcore-web`), or the files in `/var/lib/meshcore-computer-client/{api,web}/logs` |
| Restart after changing settings | `sudo systemctl restart meshcore-api` (or `meshcore-web`) |
| Stop them starting at boot | `sudo systemctl disable --now meshcore-web meshcore-api` (`enable --now` turns them back on) |
| A new website password for both | `sudo /opt/meshcore-computer-client/configure-services.sh new-website-password` |
| Move the data to MySQL (asks for the password; stops and starts `meshcore-api`) | `sudo /opt/meshcore-computer-client/configure-services.sh migrate-database --to MySql --connection "Server=db;Database=meshcore;User=meshcore" --password-stdin` (back: `--to Sqlite --force --force`; see [DATABASE.md](DATABASE.md)) |
| Diagnostic CLI | `meshcore-cli info --connect 192.168.1.212` (stop `meshcore-api` first: a WiFi radio serves one client at a time) |

### Update

Install the newer `.deb` the same way: `sudo apt install ./meshcore-computer-client_<new version>_arm64.deb`. Both services restart
on the new version. Your settings, the website password and the data are kept. If you changed an `appsettings.json` and the new
version's default has changed too, apt asks which one to keep; the default answer keeps yours. Database changes are applied
automatically.

Coming from 1.x (one service, `meshcore-computer-client`)? The package turns the old service off and brings your data,
users, radio setting and the certificate authority phones trust over; everyone signs in again once. The 1.x data is kept in
`/var/lib/meshcore-computer-client/1.x`. See [Upgrade from 1.x](UPGRADE-1X.md).

The API on one computer and the website on another? See
[Two computers](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere).

### Remove

```bash
sudo apt remove meshcore-computer-client     # stops and removes both services; keeps settings and data
sudo apt purge meshcore-computer-client      # also deletes settings, data (messages, users, keys, certificates) and the service users
```

### Where things are

| What | Where |
|---|---|
| Programs | `/opt/meshcore-computer-client/{api,web,bridge}`, and `meshcore-cli` in `/usr/bin` |
| Settings | `/etc/meshcore-computer-client/api/appsettings.json` (radio, ports), `/etc/meshcore-computer-client/web/appsettings.json` (website, HTTPS); the website password in `appsettings.Local.json` next to each |
| The website password | `appsettings.Local.json` next to each, encrypted, readable only by that service's user |
| Data: messages, users, keys | `/var/lib/meshcore-computer-client/api` (back this up, see [backup](SETUP.md#back-up-and-move)) |
| Data: website keys, certificate | `/var/lib/meshcore-computer-client/web` |
| Logs | `journalctl -u meshcore-api`, `journalctl -u meshcore-web`, and `logs` in each data folder |
| Services | `meshcore-api.service`, `meshcore-web.service` (and `meshcore-bridge.service`, off until set up). To change how one runs without editing it: `sudo systemctl edit meshcore-api` |
| The radio bridge | settings in `/etc/meshcore-computer-client/bridge`, data in `/var/lib/meshcore-computer-client/bridge`, logs: `journalctl -u meshcore-bridge` |

Each service may only write to its own data folder; the rest of the system is read-only to it.

## Other Linux (.tar.gz)

Download `MeshCoreComputerClient-<version>-linux-x64.tar.gz` (PC) or `-linux-arm64.tar.gz` (ARM) from the
[Releases page](https://github.com/RickardPettersson/meshcore-computer-client/releases), then unpack it:

```bash
curl -LO https://github.com/RickardPettersson/meshcore-computer-client/releases/download/v<version>/MeshCoreComputerClient-<version>-linux-arm64.tar.gz
tar -xzf MeshCoreComputerClient-<version>-linux-arm64.tar.gz
cd MeshCoreComputerClient-<version>-linux-arm64
```

Optional: check the download with `sha256sum -c <file>.sha256`.

Set your radio in `api/appsettings.json` (`MeshCore:Connection`), then try it with `./start-platform.sh`: the first time it sets
up the website password, then it starts both programs. Open **http://localhost:5080** and continue with
[first steps](SETUP.md#first-steps). Ctrl+C stops both. More in [RUN-LOCAL](RUN-LOCAL.md).

The programs need a few common system libraries: glibc, libstdc++, ICU (`libicu`) and OpenSSL. Most distributions have them installed.

### Start automatically (systemd)

From the unpacked folder (stop `start-platform.sh` first):

```bash
sudo ./service/install-linux-service.sh
```

It installs the same two services, in the same places, as the `.deb`: programs in `/opt/meshcore-computer-client`, settings in
`/etc/meshcore-computer-client/{api,web}` (your `api/appsettings.json` from the folder is copied there the first time), data in
`/var/lib/meshcore-computer-client/{api,web}`. Everything in [Every day](#every-day) and [Where things are](#where-things-are) applies,
except that `meshcore-cli` is linked in `/usr/local/bin`.

- **From 1.x** (its `meshcore` service in `/opt/meshcore`): the installer removes that service and brings its data over
  ([Upgrade from 1.x](UPGRADE-1X.md)).
- **Update:** unpack the new version and run its `sudo ./service/install-linux-service.sh`. Settings, the website password and data are kept.
- **A new website password:** `sudo ./service/install-linux-service.sh --new-website-password`.
- **Remove:** `sudo ./service/install-linux-service.sh --uninstall` removes both services, and keeps the programs, settings and data.

## Linux problems

| Symptom | Check |
|---|---|
| `cannot execute binary file` / `Exec format error` | Wrong CPU: `uname -m` says `aarch64` → arm64, `x86_64` → amd64/x64. A 32-bit OS isn't supported. |
| Phones can't open the site | Firewall on? With `ufw`: `sudo ufw allow from 192.168.1.0/24 to any port 5080,5443 proto tcp` (your network's addresses). |
| USB radio not found | `ls /dev/ttyACM* /dev/ttyUSB*`; set `MeshCore:Connection` to it. Running by hand? Your own user must be in `dialout`: `sudo usermod -aG dialout $USER`, then log in again. |
| apt says a dependency can't be installed | Your distribution is older than Ubuntu 20.04 / Debian 11, or isn't Debian-based: use the `.tar.gz`. |
| A service won't start | `journalctl -u meshcore-api -n 50` (or `meshcore-web`) shows why, e.g. a typo in `appsettings.json`. |
| The site says "API unreachable" | Is `meshcore-api` running? `systemctl status meshcore-api`. |
| The site says "The API refused the website password" | One side got a new password and the other didn't: `sudo /opt/meshcore-computer-client/configure-services.sh new-website-password`. |

More problems: [troubleshooting](SETUP.md#troubleshooting).
