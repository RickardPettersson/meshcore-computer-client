# Install on Windows

For Windows 10 and 11 (64-bit). No .NET install needed. Other systems: [Linux](install-linux.md), [macOS](install-macos.md).

MeshCore is two programs: **MeshCore.Api** (the radio, the data and the REST API, on this computer only) and **MeshCore.Web**
(the website for browsers and phones). You can start them by hand, or install them as two Windows services that start with
the computer. A third, **MeshCore.Bridge** (the radio bridge), is only for a radio on another computer than the API: see
[Radio bridge](SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api).

## 1. Download and unpack

1. From the [Releases page](https://github.com/RickardPettersson/meshcore-computer-client/releases), download
   `MeshCoreComputerClient-<version>-win-x64.zip`.
2. Unzip it, e.g. to `C:\MeshCore`. It holds `api\`, `web\`, `start-platform.ps1`, `meshcore-cli.exe` and `service\`.
3. Optional: check the download. `Get-FileHash <zip> -Algorithm SHA256` must match the `.sha256` file.
4. Unblock the files. Windows marks everything from a downloaded zip as "from the internet", and PowerShell then
   refuses the scripts because they aren't digitally signed. In PowerShell:

   ```powershell
   Get-ChildItem C:\MeshCore -Recurse | Unblock-File
   ```

   (Or right-click the zip → *Properties* → tick *Unblock* → OK, before unzipping it.)

## 2. Try it

Set your radio in `api\appsettings.json`: `MeshCore:Connection`, e.g. `192.168.1.212:5000` for WiFi or `COM11` for USB
(`auto` finds a USB radio by itself). Then, in PowerShell in the folder:

```powershell
.\start-platform.ps1
```

The first time, it sets up the website password between the two programs (you never see or type it), then starts both and opens
**http://localhost:5080**. Continue with [first steps](SETUP.md#first-steps). Ctrl+C stops both. More in [RUN-LOCAL](RUN-LOCAL.md).

## 3. Start automatically (two Windows services)

From an **Administrator** PowerShell, in the unpacked folder (stop `start-platform.ps1` first):

```powershell
.\service\install-windows-service.ps1 -Radio 192.168.1.212:5000
```

`-Radio` is optional (`COM11`, `auto`, or leave it out and set it later). The script:
- copies both programs to `C:\Program Files\MeshCore Computer Client` (`-InstallFolder` for another place);
- creates the services **meshcore-api** and **meshcore-web**. Both start with Windows; the website starts after the API, and both
  restart if they stop. Each runs as its own unprivileged account (`NT SERVICE\meshcore-api`, `NT SERVICE\meshcore-web`), which
  may write only its own data folder;
- sets up the website password: it puts a new one in both settings files, readable only by Administrators and that service, and
  each service encrypts it with its own keys on its first start. The password is never shown;
- opens ports 5080 and 5443 in Windows Firewall, for **private** networks only (`-NoFirewall` skips this).

Then open **http://localhost:5080**. Manage the services under *Services* (`services.msc`), or:

```powershell
Restart-Service meshcore-api
```

Restart `meshcore-api` after changing `api\appsettings.json`, and `meshcore-web` after changing `web\appsettings.json`.

| Task | Command (Administrator PowerShell, in the unpacked folder) |
|---|---|
| A new website password for both | `.\service\install-windows-service.ps1 -NewWebsitePassword` |
| Move the data to MySQL (asks for the password; stops and starts the services) | `.\service\install-windows-service.ps1 -MigrateDatabase MySql -DatabaseConnection "Server=db;Database=meshcore;User=meshcore"` (back: `-MigrateDatabase Sqlite -ReplaceDatabase`; see [DATABASE.md](DATABASE.md)) |
| Remove the services (settings and data stay) | `.\service\install-windows-service.ps1 -Uninstall` |

Don't run `start-platform.ps1` while the services run: they would compete for the radio and the ports.

Coming from 1.x? The installer brings its data over: see [Upgrade from 1.x](UPGRADE-1X.md).

The API on one computer and the website on another? See
[Two computers](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere) (`-Only api` and `-Only web`).
The radio next to another computer than the API? See [Radio bridge](SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api) (`-BridgeAddress` and `-Only bridge`).
To try the bridge first on this computer with your own radio: `.\start-platform.ps1 -Bridge -Radio 192.168.1.212:5000`.

## 4. Update

Unzip the new version to a new folder and run its `service\install-windows-service.ps1` as Administrator. It stops both services,
replaces the programs, keeps your `appsettings.json` files, the website password and the data, and starts both again. Database
changes are applied automatically.

Without the services: unzip the new version over the old folder, but keep your `api\appsettings.json`, `web\appsettings.json`
and both `data` folders.

## Where things are (services)

| What | Where (`C:\Program Files\MeshCore Computer Client`) |
|---|---|
| Programs | `api\MeshCore.Api.exe`, `web\MeshCore.Web.exe`, `meshcore-cli.exe` |
| Settings | `api\appsettings.json` (radio, ports, the website password encrypted), `web\appsettings.json` (website, HTTPS, its copy of the password) |
| Data: messages, users, keys | `api\data` (back this up, see [backup](SETUP.md#back-up-and-move)) |
| Data: website keys, certificate | `web\data` |
| Logs | `api\data\logs`, `web\data\logs` |
| The radio bridge (`-Only bridge`) | `bridge\MeshCore.Bridge.exe`, its settings in `bridge\appsettings.json` (radio, the API's address, the bridge password encrypted), logs in `bridge\data\logs`; status: `bridge\MeshCore.Bridge.exe --status` |

The encryption keys in each `data\keys` folder are protected with Windows DPAPI for the account that runs that program. After a
restore to another computer or account, users have to sign in again, phones need the new certificate, and the website password
has to be set up again (`-NewWebsitePassword`).

## Windows problems

| Symptom | Check |
|---|---|
| Phones can't open the site | Is the network set to *Private* in Windows settings? The firewall rule is for private networks only. |
| USB radio not found | Try `meshcore-cli ports`; set `MeshCore:Connection` to the `COM` port it lists. |
| A service won't start | Look in its `data\logs` folder and in *Event Viewer → Windows Logs → Application*. |
| The site says "API unreachable" | Is `meshcore-api` running? Its log says why it stopped. |
| The site says "The API refused the website password" | One side got a new password and the other didn't: run the installer with `-NewWebsitePassword`. |
| "start-platform.ps1 is not digitally signed" or "running scripts is disabled on this system" | The files still carry the downloaded-from-the-internet mark: unblock them ([step 1](#1-download-and-unpack)). Or allow scripts for that one window: `Set-ExecutionPolicy -Scope Process Bypass`. |
| Coming from 1.x | The installer finds the 1.x service, brings its data over and removes it; a 1.x you started yourself: `-Import1x <its folder>`. See [Upgrade from 1.x](UPGRADE-1X.md). |

More problems: [troubleshooting](SETUP.md#troubleshooting).
