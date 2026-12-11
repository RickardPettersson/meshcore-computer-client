# Run the whole platform on your own computer (v2.0)

> **Applies from v2.0** (Phase 9, see [SPLIT-PLAN.md](SPLIT-PLAN.md)). This page describes what works today and is
> kept up to date as the tasks in [SPLIT-TASKS.md](SPLIT-TASKS.md) are done. Still to come: the **website password**
> that secures the link between the two programs (S-11 to S-14; planned setup in [WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md)).
> Until then the link is plain HTTP on this computer's loopback address with no password, and live updates need a
> [relay account](#live-updates-the-relay-account-until-s-13).

From v2.0 the platform is two programs. Both run as ordinary **Windows console applications**: you start them, you
see their log in the window, and Ctrl+C stops them. Running them as services comes later (task S-20).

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
| Computer | Windows 10 or 11, 64-bit | Windows 10 or 11 (Linux and macOS work with `-SameWindow`) |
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
3. starts the API in its own window and waits until it answers (`/healthz`), then shows the radio's state;
4. starts the website in its own window and opens http://localhost:5080 in your browser.

The first visit asks you to create the Admin account. The website moves to HTTPS (port 5443) with its own
certificate, so the browser warns once. To trust it on this computer and on phones, see
[SETUP.md](SETUP.md#phones-https-and-install-as-app).

To stop, press **Ctrl+C** in each window (the website first), or close the windows. Both shut down cleanly.

If Windows refuses to run the script ("running scripts is disabled on this system"), allow it for this one window:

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
| `-PortOffset 10000` | Adds 10000 to all four ports (15080, 15443, 15081, 15082), for example to try 2.0 while 1.x still runs |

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

## Live updates: the relay account (until S-13)

Pages update live (new messages, delivery ticks, radio status) through one connection from the website to the API. Until
the website gets its own password (task S-13), that connection signs in with an ordinary account. Without it, the site
works but shows "Live updates are paused", and pages update when you reload them. To set it up, once:

1. On the website, sign in as the Admin and go to **Settings → Users → Add user**. Name it, for example, `web-relay`,
   with role **User** (not Admin).
2. Sign in once as that user and choose its password. The relay can't use an account that still has to change its password.
3. Give the website the account in `web\appsettings.json` (from source: `src\MeshCore.Web\appsettings.json`), under
   `Web` → `Relay`: `Username` and `Password`. Or set the environment variables `Web__Relay__Username` and
   `Web__Relay__Password`. Then restart the website. On that start it encrypts the password in the file (the value
   becomes `enc:v1:…`, readable only by this website on this computer) and says so in its window.

The website's window then says `Live updates: connected to the API's hub`.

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
| Web | `Web:Relay:Username`, `Web:Relay:Password` | (none) | The [relay account](#live-updates-the-relay-account-until-s-13) for live updates |
| Web | `Kestrel:Endpoints:Web:Url` | `http://0.0.0.0:5080` | Website over HTTP (moves browsers to HTTPS) |
| Web | `Web:Https:Port` | `5443` | Website over HTTPS, for phones |
| Web | `Web:DataDirectory` | `data` | The website's keys, HTTPS certificates, logs |

Both write log files to `logs` in their data folder, besides the window.

**Secrets are stored encrypted.** Passwords in the settings files (`Web:Relay:Password`, `Web:Https:CertificatePassword`,
and from S-12/S-13 the website password) are kept as `enc:v1:…` values. Type one in as plain text and the program encrypts
it in the file on its next start. The encrypted value can be read only by that program, on that computer, as that
Windows user, so it can't be copied to another computer: set it again there. From source, put your own settings in
`appsettings.Local.json` next to `appsettings.json`: it is read after it and ignored by git.

## Troubleshooting

| You see | Do this |
|---|---|
| `start-platform.ps1`: "Ports … are already in use" | MeshCore is already running: 1.x as a window or a service, or another copy. Stop it, or use `-PortOffset 10000`. |
| `start-platform.ps1`: "MeshCore.Api didn't answer" | Read the API's window: it says why it stopped (for example a settings file with a typo). |
| Website: "API unreachable" | The API isn't running yet, or has stopped. Start it; the page carries on by itself. |
| Website: "Live updates are paused" | No [relay account](#live-updates-the-relay-account-until-s-13) yet, or the API was restarted (it resumes by itself). Reloading the page also shows new messages. |
| The browser warns about the certificate | Expected the first time: the website makes its own. See [SETUP.md](SETUP.md#phones-https-and-install-as-app) to trust it. |
| API: "Radio busy" / reconnecting every 2 minutes | Another program (often the phone app) is using the companion. Disconnect it. |
| "Running scripts is disabled on this system" | Run `Set-ExecutionPolicy -Scope Process Bypass` in that window first. |
