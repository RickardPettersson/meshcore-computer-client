# Setup Guide

How to set up MeshCore Computer Client on a computer that's always on, connect it to your radio, and use it
from phones and desktops on your network.

## Install

First install it on your computer. Every package is self-contained: **no .NET install needed**.

| Computer | Package | Guide |
|---|---|---|
| Windows 10/11 (64-bit) | `MeshCoreComputerClient-<version>-win-x64.zip` | [Install on Windows](install-windows.md) |
| Ubuntu, Debian, Linux Mint, Raspberry Pi OS (64-bit) | `meshcore-computer-client_<version>_amd64.deb` / `_arm64.deb` | [Install on Linux](install-linux.md) |
| Other Linux (64-bit) | `MeshCoreComputerClient-<version>-linux-x64.tar.gz` / `-linux-arm64.tar.gz` | [Install on Linux](install-linux.md#other-linux-targz) |
| Mac (Apple silicon or Intel) | `MeshCoreComputerClient-<version>-osx-arm64.tar.gz` / `-osx-x64.tar.gz` | [Install on macOS](install-macos.md) |

Download them from the [Releases page](https://github.com/RickardPettersson/meshcore-computer-client/releases).
Coming from 1.x? Your data, users and the certificate phones trust come over: see [Upgrade from 1.x](UPGRADE-1X.md).
Each guide covers downloading, starting it automatically, updating, where its files are, and problems specific to that system.
This page covers everything that's the same everywhere.

## What you need

- A **MeshCore companion radio** running the **WiFi** or **USB** companion firmware. The BLE build doesn't work.
  - **WiFi:** note the radio's IP address and port (default 5000), e.g. `192.168.1.212:5000`. Heltec V4: see [HELTEC-V4-WIFI.md](HELTEC-V4-WIFI.md) to build and flash the WiFi firmware.
  - **USB:** plug it in. The app finds it by itself, or you can name the port (`COM11`, `/dev/ttyACM0`, `/dev/cu.usbmodem1101`).
- A computer on the same network as your phones, ideally one that's always on.

## Settings

The app is two programs, **MeshCore.Api** (the radio) and **MeshCore.Web** (the website), and each has its own
`appsettings.json`:

| Installed with | API settings | Website settings |
|---|---|---|
| A release folder (console apps, or the Windows/macOS services) | `api/appsettings.json` | `web/appsettings.json` |
| The Linux `.deb` | `/etc/meshcore-computer-client/api/appsettings.json` | `/etc/meshcore-computer-client/web/appsettings.json` |

Restart that program (or its service, `meshcore-api` / `meshcore-web`) after changing its file.

**API** (`api/appsettings.json`):

| Setting | What it is |
|---|---|
| `MeshCore:Connection` | `192.168.1.212:5000` (WiFi), `COM11` / `/dev/ttyACM0` / `/dev/cu.usbmodem1101` (USB on Windows / Linux / macOS), `auto` (find a USB radio) or `simulator` (no radio) |
| `MeshCore:DataDirectory` | Where the database, users, keys and logs go (default `data` next to the program; `/var/lib/meshcore-computer-client/api` with the `.deb`) |
| `Kestrel:Endpoints:Local:Url` | REST API for your own scripts, default `http://127.0.0.1:5081` (this computer only). `Api:LocalEndpoint:Enabled=false` turns it off. |
| `Kestrel:Endpoints:Internal:Url` | REST API for the website, default `http://127.0.0.1:5082`. On the network only over HTTPS: see [Two computers](#two-computers-the-api-with-the-radio-the-website-elsewhere). |
| `Api:Website:Password` | The website password, encrypted (`enc:v1:…`). Set by the installers or `MeshCore.Api website-password` ([WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md)). |
| `BatteryLog` | Battery history of "my devices": `Enabled`, `Interval` (`01:00:00`), `Retention` (`90.00:00:00`). See [Battery history](#battery-history). |
| `RouteMap` | Routes of received messages (the repeaters each one went through), for the [route map](#route-map): `Enabled` (`true`), `Retention` (`90.00:00:00`; the messages themselves stay), `MaxHopKm` (`100`: the longest hop accepted when repeaters share a path hash). |
| `Images` | Photo sharing in chats: `Enabled`, `DefaultExpiry` (`1h`, `12h`, `24h`, `72h` or `keep`), `MaxDimension` (1600 px). See [Images](#images). |

**Website** (`web/appsettings.json`):

| Setting | What it is |
|---|---|
| `Kestrel:Endpoints:Web:Url` | Website over HTTP, default `http://0.0.0.0:5080` (whole network) |
| `Web:Https` | Website over HTTPS: `Enabled` (default on), `Port` (5443), `RedirectHttp`, and optionally your own `CertificatePath` / `CertificatePassword` (.pfx) |
| `Web:ApiBaseUrl` | Where the API is, default `http://127.0.0.1:5082` |
| `Web:Api:Password` | The same website password, encrypted with the website's own keys. Set by the installers or `MeshCore.Web api-password`. |
| `Web:DataDirectory` | The website's keys, HTTPS certificates and logs (default `data`; `/var/lib/meshcore-computer-client/web` with the `.deb`) |
| `Web:MapTileUrl`, `Web:MapAttribution` | Another map tile server (default OpenStreetMap) |

**Both:** `Serilog:MinimumLevel` sets the log detail (`Information` by default; set `Override:MeshCore` to `Debug` when
troubleshooting).

You can also override any setting on the command line, e.g. `MeshCore.Api --MeshCore:Connection=COM7`, or with an environment
variable, e.g. `MeshCore__Connection=COM7` (two underscores).

## First steps

1. Open **http://localhost:5080** (or **http://&lt;computer's IP&gt;:5080** from another device) and create the **Admin** account.
   That only works while there are no users.
2. Under **Settings → Users**, add accounts for others. Each new user picks their own password at first sign-in.
3. Under **Device → Node settings**, give your node a short name.

Started in a terminal, the API also gives you a console chat (`/help`).

| Port | What | Reachable from |
|---|---|---|
| 5080 | Website over HTTP (redirects to HTTPS) | your network |
| 5443 | Website over HTTPS | your network |
| 5081 | REST API for your own scripts | this computer only |
| 5082 | REST API for the website | this computer only (or the website's computer: [Two computers](#two-computers-the-api-with-the-radio-the-website-elsewhere)) |

## Phones: HTTPS and install as app

Phones need HTTPS for secure cookies, offline support, location and app install. The app makes its own certificate for your network:

1. On the phone, open **http://&lt;computer's IP&gt;:5080/Account/Certificate**. The page is also linked from the sign-in page and Settings.
2. Tap **Download certificate** and follow the steps for iPhone or Android on that page.
3. Open **https://&lt;computer's IP&gt;:5443**. There's no warning, and you can now **Add to Home Screen** to use it like an app.

The certificate covers `localhost`, the computer's name and its current IP addresses. If the computer's IP changes,
the app issues a new site certificate signed by the same authority on its next start, so phones keep trusting it.
For a stable address, give the computer a fixed IP (DHCP reservation) in your router.

Want to skip installing the certificate? Phones can accept the browser warning instead. Want your own certificate
(e.g. from your router or a domain)? Set `Web:Https:CertificatePath`.

## Battery history

The app records the battery of **this radio** and of every contact you mark as **My device** (open the contact → *Mark as my
device*; Admin only). **My devices** in the menu lists them with the last check, battery and temperature. Tap a name to open the
contact (or the Device page for this radio), or its battery for graphs over 24 hours to 90 days.

- **How often:** once an hour (`BatteryLog:Interval`). The schedule follows the last check, so restarting the app doesn't cause
  extra checks. Admins can press **Check now**.
- **How:** this radio is read directly. Other devices get a telemetry request over the mesh: one small packet per device per hour.
  Repeaters and room servers you're logged in to are asked for their status if telemetry doesn't answer.
- **The other device must allow telemetry.** In the MeshCore app's telemetry settings, choose *Allow*, or *favourites* and add this
  node as a favourite there. Otherwise every check shows as "refused" or "no answer".
- **No answer is recorded too.** A line that slopes down and then stops points to a flat battery. A steady line that suddenly turns
  into "no answer" points to something else: power, a reboot, range or the route.
- **Temperature** is recorded when the device sends one in its telemetry (most boards measure their own temperature, so it reads
  a little above the air around it). This radio's own temperature isn't available.
- **Percent** is estimated from the voltage the same way as the MeshCore app: 3.0 V is 0%, 4.2 V is 100%, in a straight line
  (single-cell Li-ion/LiPo). It reads high while charging and dips while transmitting.
- **Storage:** readings older than 90 days are deleted (`BatteryLog:Retention`). Unmarking a device keeps its history.

## Images

The 🖼 button in a chat uploads a photo and puts its link in the message. MeshCore messages are at most 160 bytes, so the
photo itself can't travel over the radio; the link does, and the recipient opens it on a phone with internet.

- **Where it goes:** [Litterbox](https://litterbox.catbox.moe) for 1 hour to 3 days (then deleted), or [Catbox](https://catbox.moe)
  for "keep" (deleted after 2 years without views). Both are free and need no account. Links look like
  `https://litter.catbox.moe/a1b2c3.jpg`.
- **What's sent:** the app shrinks the photo to 1600 px, turns it upright and re-encodes it as a JPEG. **No metadata is sent**:
  EXIF with GPS location and camera details, IPTC and XMP are all removed. Nothing is stored on this computer.
- **Who can see it:** uploads aren't listed or searchable, but anyone with the link can open it. Short random links can be
  guessed by scanners, and the Public channel can be read by everyone on the mesh. For anything private, use a short expiry and a private
  message or private channel.
- **Rules:** the hosts' own rules apply (for example, no commercial use of Catbox). Each user can upload 20 photos per 10 minutes.
- **Turn it off:** set `Images:Enabled` to `false`.

## Route map

Received messages that came through repeaters get a small **route** button (a signpost) in their chat bubble. It opens a
map: the sender, each repeater numbered in order, and this radio, with a list of the same steps and the distance of each
hop beside it. A contact's page has **Route on map** for the route your radio uses to reach it.

- **How it knows:** the radio tells the app about every packet it hears, and a flooded packet carries the ID of each
  repeater it passed. Each copy heard is a separate tab ("Heard 3 times"), with the last hop's signal. Channel messages
  are matched to their copies exactly (the app decrypts the copy with the channel's key); private messages by sender and
  time.
- **Repeater IDs are short.** By default an ID is the first byte of the repeater's public key, so several repeaters can
  share one. The map then shows its best guess, the chain with the shortest total distance, as a **dashed** line, and
  marks it "probably", with the others listed beside it. Senders that use 2- or 3-byte IDs (the "path hash mode" setting)
  leave no doubt. A hop longer than `RouteMap:MaxHopKm` (100 km) is flagged: the real repeater may be one this radio
  has never heard.
- **Where repeaters are** comes from their adverts: your contacts, and nodes heard advertising that you haven't added.
  A repeater with no known location, or an ID no known repeater has, shows as a **dotted** gap. Once its advert is heard,
  old routes fill in too.
- **What it can't show:**
  - messages received before this version, or while the app wasn't connected to the radio (the radio only reports
    packets to a connected app);
  - messages that came by a **direct route**: their path is used up on the way, so only the known route to the contact
    can be shown;
  - your own sent messages;
  - very long channel messages (from about 140 bytes of text, fewer with many hops), which don't fit in the radio's
    report.
- **Storage:** only the path and the signal of each copy are kept, never the packet itself, for 90 days
  (`RouteMap:Retention`); the messages themselves stay. `RouteMap:Enabled` set to `false` turns it off.
- **Does the radio hear anything?** For a log line per heard packet (its type, hop count and signal, never its content),
  start the API with `--Logging:LogLevel:Default=Debug --Serilog:MinimumLevel:Override:MeshCore.Api.Radio.MeshRadio=Debug`.
  Quiet stretches of an hour with nothing heard are normal on a small mesh.

## Two computers: the API with the radio, the website elsewhere

The two programs can run on different computers. For example, MeshCore.Api runs on a Raspberry Pi next to the radio, and
MeshCore.Web runs on an always-on server. On one computer you don't need any of this: the installers and start scripts
connect the two by themselves.

| Port | Program | Who may reach it |
|---|---|---|
| 5080, 5443 | the website | browsers and phones, as on one computer |
| 5082 | the API's endpoint for the website | **only the website's computer**, over HTTPS |
| 5081 | the API's endpoint for your own scripts | only the API's computer (it never listens on the network) |

How the link is protected:
- **The website password.** The website signs in to the API with it, and both computers keep it encrypted. Carry it from
  one computer to the other by **typing or pasting it into the prompt**, for example in a remote desktop or SSH session.
  **Never send it by mail or chat.**
- **HTTPS with a pinned certificate.** Over the network the API's port 5082 must use HTTPS, or the API refuses to start.
  The API makes its own certificate for it, and the website accepts that one certificate only, by its SHA-256
  **thumbprint**. The thumbprint isn't secret.
- **The firewall.** Port 5082 is open only for the website computer's address.

Below, the API's computer is `192.168.1.20` and the website's is `192.168.1.30`: use your own addresses. Give both
computers fixed addresses, for example a DHCP reservation in your router. First install the release package for each
computer, following its install guide ([Windows](install-windows.md), [Linux](install-linux.md), [macOS](install-macos.md)).

### Windows (services)

**1. On the API's computer**, in an Administrator PowerShell in the unzipped folder:

```powershell
.\service\install-windows-service.ps1 -Only api -WebsiteAddress 192.168.1.30 -Radio 192.168.1.212:5000
```

It does the following:
- installs only `meshcore-api`;
- makes its port 5082 HTTPS on the network;
- opens 5082 in Windows Firewall for `192.168.1.30` only;
- makes a website password.

At the end it shows the command to run on the website's computer, with the API's thumbprint, and the website password.
The password is shown **only this once**. Keep this window open.

**2. On the website's computer**, in an Administrator PowerShell in the unzipped folder, run the command it showed:

```powershell
.\service\install-windows-service.ps1 -Only web -ApiUrl https://192.168.1.20:5082 -ApiThumbprint 3F9A…
```

It asks for the website password: paste it (nothing shows) and press Enter. It installs only `meshcore-web`. Open
**http://192.168.1.30:5080**: the setup page (or the sign-in page) comes from the API, so the link works.

### Linux (.deb)

**1. On the API's computer.** Turn the website off:

```bash
sudo systemctl disable --now meshcore-web
```

Then make port 5082 HTTPS on the network. In `/etc/meshcore-computer-client/api/appsettings.json`, set
`Kestrel:Endpoints:Internal:Url` to `https://0.0.0.0:5082`:

```bash
sudo nano /etc/meshcore-computer-client/api/appsettings.json
```

Make the website password:

```bash
sudo /opt/meshcore-computer-client/configure-services.sh website-password
```

It shows the password once, and the API's thumbprint, then restarts `meshcore-api`. Keep the terminal open.

Open 5082 for the website's computer only, for example with `ufw`:

```bash
sudo ufw allow from 192.168.1.30 to any port 5082 proto tcp
```

**2. On the website's computer.** *Mask* the API, so starting the website doesn't start it too (the website's service
asks for the API's by default):

```bash
sudo systemctl mask --now meshcore-api
```

Set `Web:ApiBaseUrl` to `https://192.168.1.20:5082` in `/etc/meshcore-computer-client/web/appsettings.json`:

```bash
sudo nano /etc/meshcore-computer-client/web/appsettings.json
```

Give the website the password and the thumbprint:

```bash
sudo /opt/meshcore-computer-client/configure-services.sh api-password --thumbprint 3F9A… --check
```

It asks for the password: paste it and press Enter. `--check` asks the API whether it's right. Then the command restarts
`meshcore-web`.

Don't use `configure-services.sh new-website-password` on a computer that runs only one of the two: it is for both on
one computer.

### By hand (console apps, macOS, or a mix)

The programs' own commands do the same, run as the user that runs the program.

On the API's computer:
1. Set `Kestrel:Endpoints:Internal:Url` to `https://0.0.0.0:5082` in `api/appsettings.json`.
2. Make the password: `./api/MeshCore.Api website-password`. It shows the password and the thumbprint.
3. Start or restart the API.

On the website's computer:
1. Set `Web:ApiBaseUrl` to `https://192.168.1.20:5082` in `web/appsettings.json`.
2. Give it both: `./web/MeshCore.Web api-password --thumbprint <thumbprint> --check`.
3. Start or restart the website.

[WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md) explains the commands in detail. On a Mac, macOS's firewall can't allow a port
for one address only. Use your router or another computer's firewall, or keep both programs on the Mac.

### Change the password

Do the two steps again: first on the API's computer, then on the website's.
- **Windows:** first `-Only api -NewWebsitePassword` on the API's computer, then on the website's computer the
  `-Only web …` command it shows. There you can leave out `-ApiUrl` and `-ApiThumbprint` if they haven't changed, but
  add `-NewWebsitePassword`.
- **Linux:** first `configure-services.sh website-password` on the API's computer, then `configure-services.sh
  api-password --check` on the website's.

Until the website has the new password, its pages say "The API refused the website password". Change it if it may have
been seen, and when someone who knew it leaves.

### Names and the certificate

The website trusts the API's certificate by its thumbprint, whatever names it carries, so an IP address in
`Web:ApiBaseUrl` is fine. To put names in the certificate anyway, list them in `Api:Internal:HostNames` on the API's
computer, for example `[ "192.168.1.20", "pi.home.lan" ]`.

The certificate (and so the thumbprint) changes only when:
- you change `HostNames`;
- you change the address in `Kestrel:Endpoints:Internal:Url`;
- ten years have passed.

After a change, give the website the new thumbprint (`api-password --thumbprint`, or `-ApiThumbprint` on Windows).
`MeshCore.Api website-password --thumbprint` shows the current one, run as the API's user. The API's log also shows it on
every start.

### Two-computer problems

| The website's page says | Check |
|---|---|
| "API unreachable" | Is the API running? Does `Web:ApiBaseUrl` have the right address? Is 5082 open for the website's address? Test from the website's computer: `curl -k https://192.168.1.20:5082/healthz` (Windows: `curl.exe`). |
| "The API's certificate doesn't match" | It shows both thumbprints. Give the website the API's current one. If the API's thumbprint didn't change, something else answers at that address. |
| "The API refused the website password" | The two sides have different passwords: do [Change the password](#change-the-password). After 5 wrong tries in a minute, the API blocks the website's address for 5 minutes. |
| The API won't start: "listens on the network over plain HTTP" | `Kestrel:Endpoints:Internal:Url` must start with `https://` when it isn't `127.0.0.1`. |
| The website won't start: "plain HTTP to another computer" | `Web:ApiBaseUrl` must start with `https://`. |

## Back up and move

- **Back up both data folders** (`api/data` and `web/data` next to the programs, or `/var/lib/meshcore-computer-client/api`
  and `/web` with the `.deb`). Stop both programs first so the database is consistent.
  - The API's holds messages (`meshcore.db`), users (`appsettings.auth.json`), its encryption keys (`keys/`), the
    certificate for its website endpoint (`internal-https/`) and the logs.
  - The website's holds its own keys (`keys/`), the certificates phones trust (`https/`) and its logs.
  - Back up both `appsettings.json` files too: they hold the encrypted website password and your changes.
- **Each `keys/` folder belongs to the files encrypted with it**: the users file and the API's website password, or the
  website's certificates and its copy of the password. On Windows they're protected with DPAPI for the account that runs
  the program (for the services, `NT SERVICE\meshcore-api` and `NT SERVICE\meshcore-web`). On Linux and macOS they're
  plain files: keep the data folders readable only by the account that runs each program.
- If you restore to another computer or account, the encrypted values can't be read there. Set a new website password
  ([WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md)); users may have to sign in again, and a new certificate may be made, so
  phones then need the new certificate.
- **Updating** is covered in each install guide. Database changes are applied automatically on start.

## Build it yourself

Needs the .NET 10 SDK, on any of the systems above:

```bash
git clone https://github.com/RickardPettersson/meshcore-computer-client.git
cd meshcore-computer-client
./build/package.ps1 -Version 2.0.0-dev.1 -Runtime win-x64       # or linux-x64, linux-arm64, osx-arm64, osx-x64
```

It needs PowerShell. The package goes in `artifacts/release/`, and unpacked in `artifacts/stage/<name>/`: the API in
`api/` (`MeshCore.Api.exe` or `MeshCore.Api`, with its `appsettings.json`), the website in `web/` (`MeshCore.Web`, its
`appsettings.json` and the `wwwroot` folder), `meshcore-cli`, the start scripts and `service/` (the installer for the two
services). Build macOS packages on a Mac so they get signed. The `.deb` is built only on Linux (it needs `dpkg-deb`).
`-TestInstall` also installs, checks, updates and uninstalls the services on that computer (it needs admin or sudo; it's
meant for CI runners).

## Troubleshooting

| Symptom | Check |
|---|---|
| Status pill says **"In use elsewhere"** | The WiFi radio serves one client at a time. Close the phone app or `meshcore-cli`. The app retries after 2 minutes. |
| **"Offline"**, can't reach the WiFi radio | Is it on the same network, and does `ping <ip>` work? If ping works but the port doesn't, power-cycle the radio. |
| USB radio not found | Companion **USB** firmware? Try `meshcore-cli ports`, then set `MeshCore:Connection` to the port. |
| Phone can't open the site | Same WiFi network? Firewall allows 5080/5443? Use the computer's IP, not its name. |
| Browser warns about the certificate | Install the certificate ([phones](#phones-https-and-install-as-app)), or check the address is one the certificate covers (listed in the log at start). |
| Website says "The API refused the website password" | The two programs have different passwords: [WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md#when-something-is-wrong). |
| Something else | Look in the log files (`logs` in each program's data folder). Set `Serilog:MinimumLevel:Override:MeshCore` to `Debug` for more detail. |

Problems specific to one system: [Windows](install-windows.md#windows-problems), [Linux](install-linux.md#linux-problems),
[macOS](install-macos.md#macos-problems).
