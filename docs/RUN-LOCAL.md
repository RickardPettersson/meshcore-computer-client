# Run the whole platform on your own computer (v2.0)

> **Applies from v2.0** (Phase 9, see [SPLIT-PLAN.md](SPLIT-PLAN.md)). This page describes the target, and is kept up to
> date as the tasks in [SPLIT-TASKS.md](SPLIT-TASKS.md) are done. Since S-09 the two programs are the app: start them
> as in [Starting them by hand](#starting-them-by-hand). Not there yet: `start-platform.ps1` (S-10), pairing and the
> secured link (S-11 to S-14; until then the link is plain HTTP on loopback). Until S-14, live updates need a relay
> account: set `Web:Relay:Username` and `Web:Relay:Password` as described under S-07 in SPLIT-TASKS.md.

From v2.0 the platform is two programs. Both run as ordinary **Windows console applications**: you start them, you
see their log in the window, and Ctrl+C stops them. Running them as Windows services is optional ([install-windows.md](install-windows.md)).

| Program | What it does | Window shows |
|---|---|---|
| **`MeshCore.Api`** | The **only** part that talks to the radio: it holds the **TCP connection to the companion** over your network (for example `192.168.1.212:5000`), or USB. It stores messages, contacts, users and battery history, and serves the REST API. | Radio log, plus the console chat (type to send to the current channel, `/help` for commands) |
| **`MeshCore.Web`** | The website for browsers and phones. It has no radio connection and no database: everything goes through the API over a secured local link. | Website log |

```
Phone / browser ──► MeshCore.Web (5080 / 5443) ──mTLS 127.0.0.1:5082──► MeshCore.Api ──TCP 5000──► companion radio
```

## What you need

| | From a release (recommended) | From source (developers) |
|---|---|---|
| Windows | Windows 10 or 11, 64-bit | Windows 10 or 11, or Linux or macOS |
| .NET | **Nothing**: both programs are self-contained | **.NET 10 SDK** (`dotnet --version` shows 10.x) |
| Download | `MeshCoreComputerClient-<version>-win-x64.zip` from [Releases](https://github.com/RickardPettersson/meshcore-computer-client/releases) | `git clone https://github.com/RickardPettersson/meshcore-computer-client` |
| Radio | A MeshCore companion running the **WiFi** companion firmware on your network (or USB). Only one program can use it at a time, so close the phone app's connection first. | Same, or the built-in simulator |
| Ports free on this computer | 5080, 5443 (website), 5081, 5082 (API, this computer only) | Same |

## Quick start: one command

The release zip and the repository both have **`start-platform.ps1`**. It starts both programs, each in its own
console window, in the right order:

```powershell
.\start-platform.ps1
```

The first time, it also:

1. asks for your radio's address and writes it to the API's settings (`MeshCore:Connection`, for example `192.168.1.212:5000`);
2. starts the API and waits until `/healthz` answers;
3. **pairs** the website with the API (`MeshCore.Api pair-web --name local`). That creates the website's client
   certificate in the website's data folder, readable only by your Windows user;
4. starts the website and opens http://localhost:5080 in your browser.

The first visit asks you to create the Admin account, as in 1.x. Close a window, or press Ctrl+C in it, to stop that program.

Useful options:

| Option | Does |
|---|---|
| `-Simulator` | Uses the built-in radio simulator instead of a real radio (nothing is transmitted) |
| `-Radio 192.168.1.212:5000` | Sets or changes the radio address |
| `-SameWindow` | Runs both in this one window with prefixed output (`[api]`, `[web]`), stopping both on Ctrl+C |

## Starting them by hand

Start the **API first**, because the website needs it. Open two PowerShell windows.

**From a release** (in the unpacked folder):

```powershell
.\api\MeshCore.Api.exe --MeshCore:Connection=192.168.1.212:5000
```

```powershell
.\web\MeshCore.Web.exe
```

**From source** (in the repository folder):

```powershell
dotnet run --project src/MeshCore.Api -- --MeshCore:Connection=192.168.1.212:5000
```

```powershell
dotnet run --project src/MeshCore.Web
```

Use `--MeshCore:Connection=simulator` instead of an address to try it without a radio.

**Pairing by hand** (once, if you don't use `start-platform.ps1`). With the API running, open a third window and run:

```powershell
.\api\MeshCore.Api.exe pair-web --name local --out .\web\data\api-client.pfx
```

It prints a one-time password. Put it in the website's settings as `Web:Api:ClientCertificatePassword`, or answer
the prompt the website shows on its next start. If the website starts unpaired, its window says so and tells you this command.

## Settings

Each program has its own `appsettings.json` next to it, and its own data folder.

| Program | Setting | Default | Meaning |
|---|---|---|---|
| Api | `MeshCore:Connection` | (none) | Radio address: `192.168.1.212:5000` for WiFi/TCP, `COM11` for USB, `simulator` |
| Api | `Kestrel:Endpoints:Internal:Url` | `https://127.0.0.1:5082` | The secured link the website uses |
| Api | `Api:LocalEndpoint:Enabled` | `true` | Token-only API on `http://127.0.0.1:5081` for your own scripts |
| Api | `MeshCore:DataDirectory` | `api\data` | Database, users, keys, internal certificates |
| Web | `Web:ApiBaseUrl` | `https://127.0.0.1:5082` | Where the API's internal endpoint is |
| Web | `Web:Api:ClientCertificate` | `data\api-client.pfx` | The certificate from pairing |
| Web | `Kestrel:Endpoints:Web:Url` | `http://0.0.0.0:5080` | Website over HTTP |
| Web | `Web:Https:Port` | `5443` | Website over HTTPS, for phones |

## Troubleshooting

| You see | Do this |
|---|---|
| Website: "Can't reach the API at https://127.0.0.1:5082" | Start the API first, and check its window for errors |
| Website: "The API refused this website's certificate" | The website isn't paired, or the pairing was revoked: run `pair-web` again |
| API: "Radio busy" / reconnecting every 2 minutes | Another program (often the phone app) is using the companion. Disconnect it. |
| "Address already in use" | 1.x is still running, as a console window or a service. Stop it first. |
