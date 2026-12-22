# Run the whole platform on your own computer

The two programs share a **website password** that secures the link between them; `start-platform.ps1` (or
`start-platform.sh` on Linux and macOS) sets it up (see [The website password](#the-website-password-once)).

The platform is two programs. Both run as ordinary **console applications** (on Windows, Linux and macOS):
you start them, you see their log in the window, and Ctrl+C stops them. To run them as two services that start with the
computer instead, see the install guide for [Windows](install-windows.md), [Linux](install-linux.md) or [macOS](install-macos.md).

| Program | What it does | Window shows |
|---|---|---|
| **`MeshCore.Api`** | The **only** part that talks to the radio: it holds the **TCP connection to the companion** over your network (for example `192.168.1.212:5000`), or USB. It stores messages, contacts, users and battery history, and serves the REST API. | Radio log, plus the console chat (type to send to the current channel, `/help` for commands) |
| **`MeshCore.Web`** | The website for browsers and phones. It has no radio connection and no database: everything goes through the API on this computer. | Website log |

```
Phone / browser ──► MeshCore.Web (5080 / 5443) ──127.0.0.1:5082──► MeshCore.Api ──TCP 5000──► companion radio
```

## What you need

| | From a release (recommended) | From source (developers) |
|---|---|---|
| Computer | Windows 10 or 11, 64-bit; or Linux / macOS ([below](#linux-and-macos-start-platformsh)) | Windows 10 or 11, Linux or macOS |
| .NET | **Nothing**: both programs are self-contained | **.NET 10 SDK** (`dotnet --version` shows 10.x) |
| Download | `MeshCoreComputerClient-<version>-win-x64.zip` from [Releases](https://github.com/RickardPettersson/meshcore-computer-client/releases), unpacked to a folder such as `C:\MeshCore` | `git clone https://github.com/RickardPettersson/meshcore-computer-client` |
| Radio | A MeshCore companion running the **WiFi** companion firmware on your network (or USB). Only one program can use it at a time, so close the phone app's connection first. | Same, or the built-in simulator |
| Ports free on this computer | 5080, 5443 (website), 5081, 5082 (API, this computer only) | Same |

The unpacked release folder looks like this:

```
start-platform.ps1     starts everything (below)
api\MeshCore.Api.exe   + appsettings.json: the radio address and the API's settings
web\MeshCore.Web.exe   + appsettings.json and wwwroot\: the website
meshcore-cli.exe       diagnostic tool for the radio
docs\                  this guide and the others
```

## Set your radio once

Open the API's settings, `api\appsettings.json` (from source: `src\MeshCore.Api\appsettings.json`), and set
`MeshCore:Connection` to your radio:

```json
"MeshCore": {
  "Connection": "192.168.1.212:5000",
```

Use the radio's IP address and port for WiFi (the companion firmware listens on 5000), or `COM11` for USB. You can also
skip this and pass `-Radio <address>` each time, or try everything with `-Simulator` first.

## Quick start: one command

The release folder and the repository both have **`start-platform.ps1`**. In a PowerShell window, in that folder:

```powershell
.\start-platform.ps1
```

It:

1. checks that the four ports are free;
2. from source only: builds both programs (the first time takes a minute);
3. the first time (or when either program has no password it can use): sets up the website password, see below;
4. starts the API in its own window and waits until it answers (`/healthz`), then shows the radio's state;
5. starts the website in its own window and opens http://localhost:5080 in your browser.

The first visit asks you to create the Admin account. The website moves to HTTPS (port 5443) with its own
certificate, so the browser warns once. To trust it on this computer and on phones, see
[SETUP.md](SETUP.md#phones-https-and-install-as-app).

To stop, press **Ctrl+C** in each window (the website first), or close the windows. Both shut down cleanly.

If Windows refuses to run the script, it's usually because the files came from a downloaded zip
("…is not digitally signed"). Unblock the folder once:

```powershell
Get-ChildItem C:\MeshCore -Recurse | Unblock-File
```

If it says "running scripts is disabled on this system" instead, allow scripts for this one window:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
```

Options:

| Option | Does |
|---|---|
| `-Simulator` | Uses the built-in radio simulator instead of a real radio (nothing is transmitted). Its data is kept apart, in the API's `data-sim` folder. |
| `-Radio 192.168.1.212:5000` | Uses this radio for this run (`COM11` for USB), instead of the one in the settings |
| `-SameWindow` | Runs both programs in this one window, and one Ctrl+C stops both. The console chat is off then (one keyboard, two programs). |
| `-NoBrowser` | Doesn't open the browser |
| `-PortOffset 10000` | Adds 10000 to all four ports (15080, 15443, 15081, 15082), for example to run a second copy beside one that's already running |
| `-NewWebsitePassword` | Makes a new website password for both programs before starting them |
| `-Bridge` | Also starts MeshCore.Bridge, the radio bridge: the bridge holds the radio (or the simulator) and the API takes it from the bridge, on this computer only (port 5083). The bridge password is set up like the website password. With `-Radio` the bridge holds that radio; your data and settings stay as they are. See [Radio bridge](SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api). |
| `-NewBridgePassword` | With `-Bridge`: makes a new bridge password for the API and the bridge before starting them |
| `-ThisComputerOnly` | Keeps the website on this computer: plain HTTP on 127.0.0.1, no HTTPS port for other devices |

### Linux and macOS: `start-platform.sh`

The Linux and macOS packages (`.tar.gz`) have **`start-platform.sh`**, which does the same in a terminal; it also works
in the repository (with the .NET 10 SDK). Unpack with `tar` (it keeps the programs executable), then, in that folder:

```bash
./start-platform.sh --simulator      # try it without a radio first
./start-platform.sh                  # the radio in api/appsettings.json
```

Both programs run in that terminal, and **Ctrl+C stops both**. It needs `curl` (to see when the programs are up). The
options are the same as above, written the Unix way: `--simulator`, `--radio <address>` (for example
`192.168.1.212:5000` or `/dev/ttyUSB0`), `--bridge`, `--port-offset <n>`, `--this-computer-only`,
`--new-website-password`, `--new-bridge-password`, `--no-browser`, `--help`.
On macOS, after a download in the browser, see [install-macos.md](install-macos.md) for the one command that lets
unsigned-by-Apple programs run. `start-platform.ps1` works there too if PowerShell is installed.

## Starting them by hand

Start the **API first**, so the website can reach it. If the website starts first, its pages say "API unreachable"
and try again every 5 seconds; they carry on by themselves once the API is up. Open two PowerShell windows.

**From a release** (in the unpacked folder):

```powershell
.\api\MeshCore.Api.exe
```

```powershell
.\web\MeshCore.Web.exe
```

**From source** (in the repository folder):

```powershell
dotnet run --project src/MeshCore.Api
```

```powershell
dotnet run --project src/MeshCore.Web
```

Any setting can be given on the command line, for example `--MeshCore:Connection=simulator` for the API.

**Visual Studio:** open `MeshCore.slnx` and pick **Platform (API + website)** or **Platform with the simulator** next to the
Start button. These are saved in `MeshCore.slnLaunch` and start both projects together (Visual Studio 2022 17.10 or
newer). The API also has a **MeshCore.Api (simulator)** launch profile of its own.

## The website password (once)

The website reaches the API only with the **website password**, which both programs keep encrypted in their settings.
`start-platform.ps1` sets it up by itself, and `.\start-platform.ps1 -NewWebsitePassword` makes a new one. Without it
every page says "The website password isn't set up" and shows the command below.

If you start the programs yourself (or from Visual Studio), set it up once: stop both programs and, in the release
folder, run:

```powershell
.\api\MeshCore.Api.exe website-password --quiet | .\web\MeshCore.Web.exe api-password --stdin
```

From source, build first, so no build messages get into the pipe; the passwords then go to the git-ignored
`appsettings.Local.json` files:

```powershell
dotnet build MeshCore.slnx
```

```powershell
dotnet run --no-build --project src/MeshCore.Api -- website-password --quiet | dotnet run --no-build --project src/MeshCore.Web -- api-password --stdin
```

Then start both again. The password is never shown. The website's window says
`Live updates: connected to the API's hub`: live updates (new messages, delivery ticks, radio status) use the same
password and need no account of their own. Other ways, and two computers: [WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md).

## Settings

Each program has its own `appsettings.json` next to it, and its own `data` folder. In a release: `api\data` and `web\data`;
from source: `src\MeshCore.Api\data` and `src\MeshCore.Web\data`.

| Program | Setting | Default | Meaning |
|---|---|---|---|
| Api | `MeshCore:Connection` | `192.168.1.212:5000` | Radio address: `IP:port` for WiFi/TCP, `COM11` for USB, `simulator` |
| Api | `Kestrel:Endpoints:Local:Url` | `http://127.0.0.1:5081` | The REST API for your own scripts (bearer token) |
| Api | `Kestrel:Endpoints:Internal:Url` | `http://127.0.0.1:5082` | Where the website reaches the API |
| Api | `MeshCore:DataDirectory` | `data` | Database, users, keys, logs |
| Web | `Web:ApiBaseUrl` | `http://127.0.0.1:5082` | Where the API's internal endpoint is |
| Web | `Web:Api:Password` | (none) | The [website password](#the-website-password-once), encrypted |
| Web | `Web:Api:CertificateThumbprint` | (none) | For an `https://` API address: the API certificate's SHA-256 thumbprint, the only one accepted ([two computers](WEBSITE-PASSWORD.md#two-computers-https-and-the-certificate-thumbprint)) |
| Api | `Api:LocalEndpoint:Enabled` | `true` | `false` turns off the scripts' endpoint (5081) |
| Api | `Api:Internal:HostNames` | (none) | Extra names and addresses for the internal endpoint's own HTTPS certificate |
| Api | `Api:Website:Password` | (none) | The same password on the API's side, encrypted |
| Web | `Kestrel:Endpoints:Web:Url` | `http://0.0.0.0:5080` | Website over HTTP (moves browsers to HTTPS) |
| Web | `Web:Https:Port` | `5443` | Website over HTTPS, for phones |
| Web | `Web:DataDirectory` | `data` | The website's keys, HTTPS certificates, logs |

Both write log files to `logs` in their data folder, besides the window. Security events (refused passwords and tokens,
blocked addresses, sign-ins, password and user changes) also go to `audit-YYYYMMDD.log` there, kept for 90 days.
The API accepts requests of at most 1 MB (photo uploads up to 25 MB) and answers larger ones with 413.

**Secrets are stored encrypted.** Passwords in the settings files (`Api:Website:Password`, `Web:Api:Password`,
`Web:Https:CertificatePassword`) are kept as `enc:v1:…` values. Type one in as plain text and the program encrypts
it in the file on its next start. The encrypted value can be read only by that program, on that computer, as that
Windows user, so it can't be copied to another computer: set it again there. From source, put your own settings in
`appsettings.Local.json` next to `appsettings.json`: it is read after it and ignored by git.

## Troubleshooting

| You see | Do this |
|---|---|
| `start-platform.ps1`: "Ports … are already in use" | MeshCore is already running, as a window, a service or another copy. Stop it, or use `-PortOffset 10000`. |
| `start-platform.ps1`: "MeshCore.Api didn't answer" | Read the API's window: it says why it stopped (for example a settings file with a typo). |
| Website: "API unreachable" | The API isn't running yet, or has stopped. Start it; the page carries on by itself. |
| Website: "The website password isn't set up" | One side or both has no password: run the [one line](#the-website-password-once), then restart both. |
| Website: "The API refused the website password" | The two sides have different passwords (often only one got a new one). Run the one line again and restart both. After too many wrong passwords the API blocks the address for 5 minutes; the website asks it at most once a minute. |
| Website: "Live updates are paused" | The API was restarted (it resumes by itself), or the website password is wrong. Reloading the page also shows new messages. |
| The browser warns about the certificate | Expected the first time: the website makes its own. See [SETUP.md](SETUP.md#phones-https-and-install-as-app) to trust it. |
| API: "Radio busy" / reconnecting every 2 minutes | Another program (often the phone app) is using the companion. Disconnect it. |
| "start-platform.ps1 is not digitally signed" | The files came from a downloaded zip: `Get-ChildItem <the folder> -Recurse \| Unblock-File`, once. |
| "Running scripts is disabled on this system" | Run `Set-ExecutionPolicy -Scope Process Bypass` in that window first. |
