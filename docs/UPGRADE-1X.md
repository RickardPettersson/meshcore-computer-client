# Upgrade from 1.x to 2.0

2.0 splits the app into two programs: **MeshCore.Api** (the radio, the data and the REST API) and **MeshCore.Web** (the
website). Your 1.x data comes over:

| What | Where it goes |
|---|---|
| Messages, contacts, channels, battery history, read and mute settings (`meshcore.db`) | the API's data folder |
| Users and their passwords (`appsettings.auth.json`) | the API's database (2.4 and later move them in on the first start) |
| The certificate authority phones trust (`https/meshcore-ca.pfx`) | the website's data folder: phones keep trusting the site, no new certificate to install |
| The radio (`MeshCore:Connection` in `appsettings.json`) | the API's `appsettings.json` |

Everyone signs in again once: 1.x sign-ins (cookies and tokens) don't carry over. Your password stays the same.

Other 1.x settings (ports, battery log, images and so on) aren't copied: if you changed any, set them again in the new
`api/appsettings.json` or `web/appsettings.json` ([settings](SETUP.md#settings)). The 1.x folder is only read, never changed: it's
your way back. Delete it once 2.0 works.

## Windows

First unblock the unzipped 2.0 folder, or PowerShell refuses its scripts as "not digitally signed":
`Get-ChildItem <the 2.0 folder> -Recurse | Unblock-File` ([details](install-windows.md#1-download-and-unpack)).

**1.x as a service** (installed with its `install-windows-service.ps1`): unzip 2.0 in a new folder and, in an
**Administrator** PowerShell there, run:

```powershell
.\service\install-windows-service.ps1
```

The installer does these steps:
1. Finds the `MeshCoreComputerClient` service and stops it.
2. Installs the two 2.0 services.
3. Brings the data over. The 1.x keys could only be read by the account 1.x ran as (LocalService), so this step runs as
   that account, once, as a scheduled task.
4. Removes the 1.x service and its firewall rules.
5. Starts 2.0.

The 1.x folder stays where it was. See [Install on Windows](install-windows.md) for the rest.

**1.x that you started yourself** (`MeshCore.Host.exe` in a window): close it, then do one of these:
- Install 2.0 as services and bring 1.x in, in an Administrator PowerShell:

  ```powershell
  .\service\install-windows-service.ps1 -Import1x C:\MeshCore
  ```

- Or keep starting it yourself. In the unzipped 2.0 folder, before its first start:

  ```powershell
  .\api\MeshCore.Api.exe import-1x --from C:\MeshCore\data
  ```

  Then start it with `.\start-platform.ps1`.

## Ubuntu, Debian, Raspberry Pi OS (.deb)

Install the 2.0 `.deb` over 1.x, as with any update:

```bash
sudo apt install ./meshcore-computer-client_<version>_arm64.deb    # or _amd64.deb on a PC
```

The package does these steps:
1. Stops the 1.x service (`meshcore-computer-client`).
2. Brings its data over into `/var/lib/meshcore-computer-client/{api,web}`, and the radio setting into
   `/etc/meshcore-computer-client/api/appsettings.json`.
3. Starts `meshcore-api` and `meshcore-web`.

The 1.x data is kept in `/var/lib/meshcore-computer-client/1.x`. Delete it once 2.0 works. The 1.x settings file
`/etc/meshcore-computer-client/appsettings.json` stays too, but 2.0 no longer reads it. See
[Install on Linux](install-linux.md).

**1.x from the .tar.gz** (the `meshcore` service in `/opt/meshcore`): unpack 2.0 and run `sudo ./service/install-linux-service.sh`.
It removes the 1.x service, brings `/opt/meshcore/data` over, and leaves `/opt/meshcore` as it was.

## macOS

**1.x started at login** (its `install-macos-service.sh`): unpack 2.0 into a **new** folder and run
`./service/install-macos-service.sh` there. It removes the 1.x LaunchAgent, brings its data over and starts 2.0.

**1.x that you started yourself:** stop it (Ctrl+C), then, in the 2.0 folder before its first start:

```bash
./api/MeshCore.Api import-1x --from ~/MeshCore/data
./start-platform.sh
```

## Two computers

Import on the computer that keeps the radio, where the API runs. The certificate authority then lands in that
computer's website data folder, as `web/data/https/meshcore-ca.import.pfx` (or `/var/lib/meshcore-computer-client/web/https/`).
That file is the authority's private key, unprotected. Copy it to the same place on the website's computer before the
website's first start there, then delete it on the API's computer. Use a USB stick or `scp`, never mail or chat. Skip
this, and phones need the new certificate once. Then connect the two computers:
[SETUP.md, "Two computers"](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere).

## The import command

The installers use `MeshCore.Api import-1x`; you can run it yourself too:

```
MeshCore.Api import-1x --from <1.x data folder> [--settings <1.x appsettings.json>] [--no-settings]
                       [--api-data <folder>] [--web-data <folder>] [--api-settings <file>] [--force]
```

| Option | Meaning |
|---|---|
| `--from` | The 1.x data folder, the one with `meshcore.db`. |
| `--settings` | The 1.x `appsettings.json`, for the radio. By default, the one next to the data folder. `--no-settings` skips it. |
| `--api-data`, `--web-data` | Where the data goes. By default, this API's data folder, and `data` in the `web` folder next to it. |
| `--force` | Replace data the API already has. The old files are kept as `*.before-1x-import`. |

Exit code 0 means everything came over. Exit code 5 means everything but the certificate authority came over, and
phones need the new certificate once (see [phones](SETUP.md#phones-https-and-install-as-app)). On Windows that happens
when the command doesn't run as the account 1.x ran as: the authority's password is protected for that account. The
website takes the authority over on its next start. Its log then says "from the 1.x certificate authority".

## Problems

| Symptom | Check |
|---|---|
| "The API already has a database" | 2.0 already started once without the 1.x data. To replace what it has with 1.x: `import-1x ... --force`. |
| Phones say the site isn't trusted after the upgrade | The authority didn't come over (exit 5, or a warning from the installer). Install the new certificate on the phones once: `http://<this computer>:5080/Account/Certificate`. |
| Sign-in fails with the old password | Was the user in the 1.x folder you imported (`appsettings.auth.json`)? A 2.0 that ran before the import has its own users: import again with `--force`. |
| The 1.x service is still there | The installer removes it only after the import worked. Its message says why it stopped; the 1.x data is unchanged. |
