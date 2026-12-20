# MeshCore Computer Client

A .NET 10 platform that connects to a [MeshCore](https://github.com/meshcore-dev/MeshCore) **companion radio** over
WiFi (TCP) or USB serial, and gives everyone on your network a chat website for it, on phones and desktops.

It is two programs:
- **`MeshCore.Api`** holds the connection to the radio, stores messages, contacts, channels and users in SQLite, and
  serves a REST API.
- **`MeshCore.Web`** is the responsive website. It has no radio or database of its own: every page goes through the API.

They run on one computer, as two console apps or two services, or on two computers (the API next to the radio, the
website elsewhere). A generated **website password** secures the link between them
([docs/WEBSITE-PASSWORD.md](docs/WEBSITE-PASSWORD.md)). A third, optional program, **`MeshCore.Bridge`** (the radio
bridge), holds the radio for an API on another computer, over its own password and HTTPS
([setup guide](docs/SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api); from version 2.2). How it's built: [docs/PLAN.md](docs/PLAN.md).

**Status:** version 2.3 adds MySQL as a choice of database, with a command to move your data there and back ([docs/DATABASE.md](docs/DATABASE.md)), and places repeaters on routes from their overheard adverts. Version 2.2 added the radio bridge, so the radio can sit next to another computer than the API (Phase 11), and 2.2.2 the heard repeats of your own channel messages; version 2.1 added the route map. See [docs/STATUS.md](docs/STATUS.md) for progress, tested hardware
and code size. Version 1.x was one program (`MeshCore.Host`); [docs/UPGRADE-1X.md](docs/UPGRADE-1X.md) brings its data over.

**Installing it for real?** Download the package for your computer from
[Releases](https://github.com/RickardPettersson/meshcore-computer-client/releases) (no .NET needed) and follow its guide:
[Windows](docs/install-windows.md), [Linux](docs/install-linux.md) (a `.deb` for Ubuntu, Debian and Raspberry Pi OS, or a `.tar.gz`)
or [macOS](docs/install-macos.md) (Apple silicon or Intel). The [setup guide](docs/SETUP.md) covers settings, HTTPS for phones, two computers, the radio bridge and backups. The data is kept in SQLite, or from version 2.3 in MySQL if you prefer ([docs/DATABASE.md](docs/DATABASE.md)).
From version 2.4 it also runs in a Kubernetes cluster with Argo CD, with the radio at home behind the radio bridge
([docs/KUBERNETES.md](docs/KUBERNETES.md)).

**Radio:** a Heltec V4 over WiFi works well. [docs/HELTEC-V4-WIFI.md](docs/HELTEC-V4-WIFI.md) shows how to build and flash the WiFi companion firmware.

**Releases** are built by GitHub Actions ([release.yml](.github/workflows/release.yml)) when a version tag is pushed.
Each platform (`win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`) is built and smoke-tested on its own runner.
On all but `osx-x64` the two services are also installed, updated (from 1.4 too) and removed there, and the `.deb`
packages are installed, checked and purged:

```bash
git tag v2.0.0
git push origin v2.0.0
```

The same build can be run by hand: `./build/package.ps1 -Version 2.0.0 -Runtime linux-arm64` gives `artifacts/release/*.tar.gz`
(`.zip` for Windows). Build macOS packages on a Mac, so they get signed.

Developer reference for the radio protocol, with pinned firmware sources: [docs/PROTOCOL.md](docs/PROTOCOL.md).

## Requirements

- .NET 10 SDK to build or develop. The released Windows zip needs nothing installed.
- A MeshCore companion radio running the **WiFi** or **USB** companion firmware (the BLE build is not supported)

## Run (development)

The quickest way, from the repository folder (builds both programs, starts them in order, opens the browser):

```powershell
.\start-platform.ps1                          # the radio in src/MeshCore.Api/appsettings.json
.\start-platform.ps1 -Radio 192.168.1.212:5000
```

The whole guide, for a release and from source, is [RUN-LOCAL.md](docs/RUN-LOCAL.md). By hand: the app is two programs: `MeshCore.Api` (the radio, the database and the REST API) and `MeshCore.Web` (the website).
Start the API first, in its own terminal. Set the radio address in `src/MeshCore.Api/appsettings.json`
(`MeshCore:Connection`), or pass it on the command line:

```bash
dotnet run --project src/MeshCore.Api -- --MeshCore:Connection=192.168.1.212:5000
```

Then start the website in a second terminal:

```bash
dotnet run --project src/MeshCore.Web
```

The API's terminal gets a console chat: type text to send it to the current channel, or `/help` for the commands. The API
keeps its data in `src/MeshCore.Api/data/`: the SQLite database, encryption keys, and `appsettings.auth.json` with the
users. The website keeps its own keys and HTTPS certificate in `src/MeshCore.Web/data/`. More in
[RUN-LOCAL.md](docs/RUN-LOCAL.md), including the one-time website password that links the two programs.

## Website

Open **http://localhost:5080** on this computer, or **http://&lt;this computer's IP&gt;:5080** from a phone on the same network.

1. The first visit asks you to create the **Admin** account.
2. As Admin, add people under **Settings → Users**. Each new user gets a temporary password and chooses their own at first sign-in.
3. On a phone you get a bottom tab bar. On a desktop you get a sidebar. Light/dark follows the system, with a toggle in Settings.
4. Chats are **live**: new messages appear without reloading, delivery ticks go ✓ → ✓✓, and each user has their own unread badges. **Mute** a busy chat (the bell button in the chat) to grey it out in the list and keep it out of the unread count and pop-ups; opening it still shows a "New messages" line where the unread ones start.
   On a phone, use the browser's "Add to Home Screen" to open it like an app.
5. In a channel, tap a sender's name to message them privately. That works when they're in your contacts under that exact name
   (channel messages only carry the name). Other names open a page explaining how to get them into your contacts:
   they send an advert, or you swap contact cards. It also has a button to send your own advert.
6. **Share a photo** with the 🖼 button next to the message box, or paste an image into it. The app shrinks the photo, removes
   its EXIF data (including GPS location) and uploads it to [Litterbox](https://litterbox.catbox.moe) (deleted after
   1 hour to 3 days) or [Catbox](https://catbox.moe) (kept), then puts the short link (~36 characters) in your message.
   Uploads aren't listed anywhere, but **anyone with the link can open it**, and messages in the Public channel can be read by
   everyone on the mesh. An Admin chooses how long photos stay online under Settings → Photos. See [setup](docs/SETUP.md#images).
7. Web addresses in messages are links that open in a new tab.
8. **Battery:** shown as % and volts (Device page, dashboard, and a contact's status and telemetry). Mark contacts as **My device**
   (contact page) and the app checks their battery and temperature once an hour, together with this radio's battery. **My devices**
   in the menu shows each one, and graphs per device (24 h to 90 days) with the checks that got no answer, so you can tell a flat
   battery from a device that's gone for another reason.
   See [setup](docs/SETUP.md#battery-history).
9. **Map:** on the Contacts page, tick the contacts you want and press **Show on map**, or press it with none ticked to see
   them all. It uses free OpenStreetMap tiles (no account or key); contacts that share no location are counted but not shown.
   To use another tile server, set `Web:MapTileUrl` and `Web:MapAttribution` in `appsettings.json`.

Windows may ask to allow the website through the firewall the first time, so phones can reach port 5080 (the service
installers add the rule themselves).
For phones, use **HTTPS on port 5443**. The app makes its own certificate; open `/Account/Certificate` on the phone to install it (see the [setup guide](docs/SETUP.md#phones-https-and-install-as-app)).

| Port | What | Reachable from |
|---|---|---|
| 5080 | Website over HTTP (redirects to HTTPS) | your network (`Kestrel:Endpoints:Web`, website) |
| 5443 | Website over HTTPS | your network (`Web:Https`, website) |
| 5081 | REST API for your own scripts | this computer only (`Kestrel:Endpoints:Local`, API) |
| 5082 | REST API for the website | this computer only, or the website's computer over HTTPS (`Kestrel:Endpoints:Internal`, API) |

## REST API

`MeshCore.Api` listens on two endpoints with the same `/api/v1` routes:

| Endpoint | Address | Who | Sign-in |
|---|---|---|---|
| **Local** | http://127.0.0.1:5081 | your own scripts on this computer | a bearer token, nothing else |
| **Internal** | http://127.0.0.1:5082 | the website (`MeshCore.Web`) | the website password, plus the signed-in user's token |

- The local endpoint only ever listens on this computer: the API won't start if `Kestrel:Endpoints:Local:Url` points
  anywhere else. Set `Api:LocalEndpoint:Enabled` to `false` to turn it off.
- The internal endpoint may listen on the network only over **HTTPS**: then the API makes its own certificate for it
  and the website pins its thumbprint. Over plain HTTP it must stay on 127.0.0.1. See
  [docs/WEBSITE-PASSWORD.md](docs/WEBSITE-PASSWORD.md).
- A token works only on the endpoint that issued it. Scripts use the local endpoint; the rest of this section does.

In Development, you can explore and try every endpoint at http://127.0.0.1:5081/scalar.

```bash
# First run: create the Admin (only works once)
curl -X POST http://127.0.0.1:5081/api/v1/auth/setup -H "content-type: application/json" -d "{\"username\":\"admin\",\"password\":\"choose a long password\"}"
```

Send the returned `accessToken` as `Authorization: Bearer <token>`. Later sign-ins use `POST /api/v1/auth/token`
(at most 10 sign-in attempts a minute per address, scripts on this computer included; reuse the token until it expires).
A token lasts 8 hours, or 30 days with `"rememberMe": true` (`Auth:TokenLifetime`, `Auth:RememberedTokenLifetime`).
`POST /api/v1/auth/renew` with a valid token returns a fresh one of the same kind.
Admins add more users with `POST /api/v1/users`. Each new user must change their temporary password at first sign-in.

**Battery history:** `PUT /api/v1/contacts/{key}/mine`, `GET /api/v1/battery` (my devices), `GET /api/v1/battery/{node}?days=7`
(`node` = `self` or a public key), `POST /api/v1/battery/check`.

**Route map:** `GET /api/v1/messages/{id}/route` (each heard copy, its hops resolved to repeaters with positions) and
`GET /api/v1/contacts/{key}/route` (the known route to a contact, and the routes of its latest messages). Messages carry
`hasRoute`. For a channel message you sent, the route is its heard repeats (`sent: true`): each repeater heard passing it
on.

**Images:** `POST /api/v1/images` (multipart: `file`, optional `expires` = `1h`/`12h`/`24h`/`72h`/`keep`, else the platform's setting) returns `{ url, expiresAt, … }`. `GET /api/v1/images/settings` shows how long photos stay online; `PUT` with `{ "defaultExpiry": "24h" }` changes it (Admin).

**Live updates:** connect a SignalR client to `http://127.0.0.1:5081/api/v1/hub`. Send the token as a bearer header,
or as `?access_token=` for WebSockets. It sends `message` (new message, delivery status, or a route heard after the message), `radio`, `contacts` and `channels` events.

> The WiFi firmware serves **one client at a time**. While the API runs, don't connect the phone app or
> `meshcore-cli` to the same radio. If something else takes the radio over, the app waits 2 minutes before reconnecting.

## Radio features

- **Device → Node settings** (Admin): name, location, LoRa settings, TX power, tuning, preferences, and private key backup and restore.
  Change LoRa settings only to match your local mesh; with the wrong settings the node goes silent.
- **Device → My contact card**: your signed advert, for friends to import. Admins import cards under **Contacts → Import**.
- **Contacts → (a contact)**: trace route, telemetry, share, export card, favourite, and rename. For repeaters and room servers you can also log in and check status.
  After an admin login, turn on **CLI command** in that repeater's chat to send remote CLI commands; the replies appear in the chat.
- **Route map**: a received message's route button shows the repeaters it went through on a map, and a contact's
  **Route on map** shows how it's reached. Your own channel messages show their **heard repeats**: the repeaters heard
  passing them on. See [the setup guide](docs/SETUP.md#route-map).
- **Heard nodes**: when "add contacts manually" is on, newly heard nodes are listed on the Contacts page to add.

## Try it without a radio

The built-in simulator acts like a companion radio. It has contacts, channels, nodes that chat now and then, ACKs, and occasional replies.
Nothing is transmitted.

```powershell
.\start-platform.ps1 -Simulator
```

Or by hand, in two terminals (see [RUN-LOCAL.md](docs/RUN-LOCAL.md)):

```bash
dotnet run --project src/MeshCore.Api -- --MeshCore:Connection=simulator --MeshCore:DataDirectory=data-sim
dotnet run --project src/MeshCore.Web
```

## Diagnostic CLI

```bash
dotnet run --project tools/MeshCore.Cli -- info --connect 192.168.1.212
```

The CLI commands are `ports`, `info`, `contacts`, `channels`, `messages`, `listen`, `send`, `send-channel`, `advert` and `cli`.
`cli` runs a command on the radio itself (firmware v14+), e.g. `cli get wifi.ip` or `cli set wifi.ssid MyNetwork`.

## Screenshots

Version 1.1.0, with the built-in radio simulator. The website looks the same in 2.0.

**Desktop**

![Channel chat on a desktop: messages with sender, hops and signal; the photo button next to the message box](docs/screenshots/v1.1.0-chat-desktop.png)

| Dashboard | Contacts | Device |
|---|---|---|
| ![Dashboard with node, battery, contacts, channels and recent chats](docs/screenshots/v1.1.0-dashboard.png) | ![Contacts list with type, route, key and actions](docs/screenshots/v1.1.0-contacts.png) | ![Device page with connection, node, hardware and actions such as sending an advert](docs/screenshots/v1.1.0-device.png) |

**Phone**

| Chats | Channel | Private chat |
|---|---|---|
| <img src="docs/screenshots/v1.1.0-chats-phone.png" alt="Chat list on a phone with unread badges" width="240"> | <img src="docs/screenshots/v1.1.0-chat-phone.png" alt="Public channel on a phone" width="240"> | <img src="docs/screenshots/v1.1.0-direct-phone.png" alt="Private chat with Alice on a phone, delivered tick" width="240"> |

New screenshots for a later version: see [build/take-screenshots.cs](build/take-screenshots.cs).

## Develop

```bash
dotnet test MeshCore.slnx
```

After a change to the data model (`src/MeshCore.Data`), add a migration for every database, then check them:

```powershell
./build/add-migration.ps1 <Name>
./build/add-migration.ps1 -Check
```

The data and API tests run on SQLite. To run them on MySQL too, set `MESHCORE_TEST_MYSQL` to a test server's
connection string (its user creates and drops a database per test); CI does this in its `mysql` job:

```powershell
$env:MESHCORE_TEST_MYSQL = "Server=127.0.0.1;Port=3306;User=root;Password=<test server password>"
./build/test.ps1 tests/MeshCore.Api.Tests
```
