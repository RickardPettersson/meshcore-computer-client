# Install on macOS

For Macs with Apple silicon (M1 and newer) or an Intel processor, on a macOS version Apple still updates. No .NET install needed.
Other systems: [Windows](install-windows.md), [Linux](install-linux.md).

MeshCore is two programs: **MeshCore.Api** (the radio, the data and the REST API, on this computer only) and **MeshCore.Web**
(the website for browsers and phones). You can start them by hand, or have them start every time you log in. A third,
**MeshCore.Bridge** (the radio bridge), holds the radio for an API somewhere else: another computer, or a Kubernetes
cluster. In the recommended setup, this Mac runs only the bridge, next to the radio, and the platform runs in a cluster:
see [KUBERNETES.md](KUBERNETES.md#7-the-radio-bridge-at-home) (`--only bridge`). For an API on another computer:
[Radio bridge](SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api).

Which Mac? Apple menu → *About This Mac*: "Apple M…" means **osx-arm64**, "Intel" means **osx-x64**.

## 1. Download and unpack

The easiest way is in Terminal, where macOS doesn't add its "downloaded from the internet" flag:

```bash
mkdir -p ~/MeshCore && cd ~/MeshCore
curl -LO https://github.com/RickardPettersson/meshcore-computer-client/releases/download/v<version>/MeshCoreComputerClient-<version>-osx-arm64.tar.gz
tar -xzf MeshCoreComputerClient-<version>-osx-arm64.tar.gz --strip-components 1
```

Optional: check the download with `shasum -a 256 -c <file>.sha256`.

**Downloaded with a browser instead?** The programs aren't notarized by Apple (that needs a paid Apple developer
account; the Apple silicon ones are signed ad hoc, which Apple silicon requires). So after a browser download, macOS says they "can't be opened" or that it "can't check them for malicious software".
Unpack the file, then clear the flag once, in the folder:

```bash
cd ~/MeshCore
xattr -dr com.apple.quarantine .
```

The service script below does this for you too.

## 2. Set your radio

Open `~/MeshCore/api/appsettings.json` (e.g. `open -e api/appsettings.json`) and set `MeshCore:Connection`. Use `192.168.1.212:5000`
for WiFi, or the USB port, e.g. `/dev/cu.usbmodem1101` (`ls /dev/cu.usb*` lists them; `auto` finds one by itself). The other settings
are in the [setup guide](SETUP.md#settings).

## 3. Try it

```bash
cd ~/MeshCore
./start-platform.sh
```

The first time, it sets up the website password between the two programs (you never see or type it), then starts both and opens
**http://localhost:5080**. macOS may ask whether to accept incoming network connections: allow it for MeshCore.Web, so phones can
reach the site. Continue with [first steps](SETUP.md#first-steps). Ctrl+C stops both. More in [RUN-LOCAL](RUN-LOCAL.md).

## 4. Start automatically (at login)

Stop `start-platform.sh` first, then:

```bash
cd ~/MeshCore
./service/install-macos-service.sh                  # or: --radio 192.168.1.212:5000 to set the radio too
```

Two LaunchAgents, **meshcore-api** and **meshcore-web**, then start both programs now and every time you log in, and restart them if
they stop. They run the programs from this folder, so keep it there. The website password is set up the same way as
`start-platform.sh` does it, and kept.

- **Restart after changing settings:** `launchctl kickstart -k gui/$(id -u)/meshcore-api` (or `meshcore-web` for `web/appsettings.json`)
- **A new website password for both:** `./service/install-macos-service.sh --new-website-password`
- **Stop them starting:** `./service/install-macos-service.sh --uninstall` (your settings and data are kept)
- They run while you're logged in. If phones should reach the site all the time, keep the Mac from sleeping (System Settings →
  Energy / Battery).

The API on one computer and the website on another? See
[Two computers](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere). The radio next to another computer than
the API? See [Radio bridge](SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api) (`--remote-bridge` and `--only bridge`).

## 5. Update

1. Unpack the new version into a new folder, e.g. `~/MeshCore-new`.
2. Copy your settings and data into it: `api/appsettings.json`, `web/appsettings.json`, `api/data` and `web/data` from `~/MeshCore`.
3. Replace the old folder with the new one (e.g. `mv ~/MeshCore ~/MeshCore-old && mv ~/MeshCore-new ~/MeshCore`).
4. Run `./service/install-macos-service.sh` again in `~/MeshCore` (or `./start-platform.sh`). The website password and the data are
   kept; database changes are applied automatically.

## Where things are

| What | Where (`~/MeshCore`) |
|---|---|
| Programs | `api/MeshCore.Api`, `web/MeshCore.Web`, `meshcore-cli` |
| Settings | `api/appsettings.json` (radio, ports, the website password encrypted), `web/appsettings.json` (website, HTTPS, its copy of the password) |
| Data: messages, users, keys | `api/data` (back this up, see [backup](SETUP.md#back-up-and-move)) |
| Data: website keys, certificate | `web/data` |
| Logs | `api/data/logs`, `web/data/logs` |
| LaunchAgents | `~/Library/LaunchAgents/meshcore-api.plist`, `meshcore-web.plist` (and `meshcore-bridge.plist` with `--only bridge`) |
| The radio bridge | `bridge/MeshCore.Bridge`, `bridge/appsettings.json`, logs in `bridge/data/logs`; status: `./bridge/MeshCore.Bridge --status` |

## macOS problems

| Symptom | Check |
|---|---|
| "can't be opened" / "can't check it for malicious software" / "is damaged" | Run `xattr -dr com.apple.quarantine .` in the folder (step 1). |
| `Bad CPU type in executable` | Wrong package: an Intel Mac needs osx-x64. (An Apple silicon Mac can run osx-x64 under Rosetta, but osx-arm64 is faster.) |
| Phones can't open the site | System Settings → Network → Firewall: allow `MeshCore.Web`. Is the Mac awake? |
| USB radio not found | `ls /dev/cu.usb*`; set `MeshCore:Connection` to the port it lists. |
| A LaunchAgent keeps stopping | `api/data/launchd-errors.log` (or `web/...`) and the logs folder say why. |

More problems: [troubleshooting](SETUP.md#troubleshooting).
