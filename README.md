# MeshCore Computer Client

A chat platform for a [MeshCore](https://github.com/meshcore-dev/MeshCore) **companion radio**. It connects to the radio
over WiFi or USB and gives everyone you add a chat website for it, on phones and desktops. It keeps the messages,
contacts and channels in a database and offers a REST API for your own scripts.

## Features

- **Live chat** in channels and private chats. New messages appear without reloading, and delivery ticks go from ✓ to ✓✓.
  A private message the sender sent again (it got no delivery tick back) is shown once. A message longer than one MeshCore
  message (160 bytes) goes out as several, split between words; the counter under the box says how many (at most 10).
  Each user has their own unread badges and pop-ups for other chats. **Mute** a busy chat to keep it out of the unread count.
- **Reply privately from a channel:** tap a sender's name. If they aren't a contact yet, a help page explains how to swap
  adverts or contact cards.
- **Photos:** the 🖼 button, or pasting an image, shrinks the photo and removes its EXIF data, GPS location included. It
  then uploads it to Litterbox or Catbox and puts the short link in your message. An Admin chooses how long photos stay
  online under **Settings → Photos**.
- **Clickable links** in messages.
- **Route map:** see the repeaters a message went through on a map. Your own channel messages show the **heard repeats**:
  each repeater your radio heard passing them on. Repeaters get their place from their signed adverts, even ones that
  aren't contacts.
- **Contact map:** your contacts with a location, on OpenStreetMap.
- **Battery history:** this radio and every contact you mark as **My device** are checked once an hour (battery %, volts
  and temperature). Graphs cover 24 hours to 90 days, with the checks that got no answer.
- **Radio settings** (Admin): name, location, LoRa settings, TX power, tuning, preferences, and private key backup and
  restore.
- **Contacts:** contact cards (share, export, import), favourites, rename, heard nodes to add, trace route and telemetry.
- **Repeaters and room servers:** log in, status and telemetry. After an admin login, you can send remote CLI commands
  from the chat.
- **Users and roles:** the first account is the Admin, who adds the others. Each new user chooses their own password at
  first sign-in. Users read and send; Admins also manage users, channels, contacts and the radio. A sign-in lasts as long
  as it's used, also when the browser is closed in between, and **Keep me signed in** keeps a phone signed in for 30
  days without use.
- **On a phone:** bottom tabs, light and dark mode, and **Add to Home Screen** to open it like an app (over HTTPS).
- **REST API and live updates** (SignalR) for your own scripts, with the same users and roles.
- **Database:** SQLite (nothing to set up) or MySQL 8. One command moves your data from one to the other and checks it
  row by row.
- **Runs your way:** on one computer, on several, or in a Kubernetes cluster. The radio can stay at home behind the
  **radio bridge** ([below](#ways-to-run-it)).
- **Secure by default:** passwords in the settings are kept encrypted. The programs link to each other over pinned HTTPS
  or a public certificate. Sign-ins have lockout and rate limits, and security events go to an audit log.
- **Built-in radio simulator** for trying it all without a radio. Nothing is transmitted.

## How it fits together

There are three programs:

| Program | What it does |
|---|---|
| **`MeshCore.Api`** | Holds the radio connection and the database, and serves the REST API. Exactly one runs per radio. |
| **`MeshCore.Web`** | The website people use. It has no radio or database of its own: every page goes through the API. |
| **`MeshCore.Bridge`** | The *radio bridge*: a small program next to the radio. It dials out to the API, so the API can run anywhere (another computer, or a cluster), and nothing next to the radio needs an open port. Optional. |

```
 radio ── WiFi/USB ── MeshCore.Bridge ──wss──▶ MeshCore.Api ◀── MeshCore.Web ◀── browsers and phones
                      (optional)               (database)       (website password)
```

The website signs in to the API with a generated **website password**, and the bridge with its own **bridge password**.

## Recommended setup

**Put a radio with the WiFi companion firmware on your home network, run the radio bridge on an always-on computer
there, and run the platform (API and website) in a Kubernetes cluster with Argo CD and MySQL.**

```
 Home network                                         Kubernetes cluster
 ────────────────────────────────────                 ─────────────────────────────────────────────
 radio (WiFi firmware) ◀── TCP ── bridge ── wss:// ──▶ ingress (public certificate)
                                (always-on PC,            ├─ /                ─▶ meshcore-web
                                 Raspberry Pi)            └─ /bridge/v1/link  ─▶ meshcore-api ─▶ MySQL
```

Why this way:
- **Nothing at home is reachable from the internet.** The bridge only connects out.
- **The website is reachable from anywhere** over HTTPS with a public certificate (Let's Encrypt). Phones need no
  certificate of their own, and **Add to Home Screen** just works.
- **The radio stays where it hears the mesh best**, and the WiFi firmware needs no cable to a computer.
- **Pods can restart or move at any time.** All data is in MySQL, and Argo CD keeps the cluster in step with the release
  you choose.

Steps:
1. **The radio:** flash the WiFi companion firmware and give the radio a fixed address. For a Heltec V4:
   [docs/HELTEC-V4-WIFI.md](docs/HELTEC-V4-WIFI.md).
2. **The platform:** deploy it with Argo CD, following [docs/KUBERNETES.md](docs/KUBERNETES.md). It covers the Secrets,
   MySQL, the ingress, the first Admin and moving an existing install into the cluster.
3. **The bridge:** install a release package on an always-on computer on the same network as the radio, and set up the
   bridge as a service that connects to the cluster
   ([docs/KUBERNETES.md, "The radio bridge at home"](docs/KUBERNETES.md#7-the-radio-bridge-at-home)). On Windows that's
   one command:

   ```powershell
   .\service\install-windows-service.ps1 -Only bridge -ApiUrl wss://meshcore.example.com/bridge/v1/link -Radio 192.168.1.212:5000
   ```

## Ways to run it

Every layout uses the same programs and the same website. Pick the one that fits:

| Layout | Where things run | Guide |
|---|---|---|
| **Bridge at home + Kubernetes** (recommended) | The bridge next to the radio; the API, website and MySQL in a cluster | [KUBERNETES.md](docs/KUBERNETES.md) |
| **One computer** | The API and website as two services on an always-on computer, with the radio on WiFi or USB | [Windows](docs/install-windows.md), [Linux](docs/install-linux.md), [macOS](docs/install-macos.md) |
| **Bridge + one computer** | The bridge next to the radio; the API and website on another computer, such as a home server | [SETUP.md, "Radio bridge"](docs/SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api) |
| **Two computers** | The API next to the radio; the website on another computer | [SETUP.md, "Two computers"](docs/SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere) |
| **Three computers** | The bridge, the API and the website each on their own | Both sections of [SETUP.md](docs/SETUP.md) above |
| **Console apps** | The programs in terminal windows, started by `start-platform.ps1` / `start-platform.sh`; good for trying it out | [RUN-LOCAL.md](docs/RUN-LOCAL.md) |
| **Without a radio** | Any of the above with the built-in simulator | [Try it without a radio](#try-it-without-a-radio) |

Any of them can keep its data in SQLite or MySQL ([DATABASE.md](docs/DATABASE.md)). In a cluster it's MySQL.

### What each release contains

Every release on the [Releases page](https://github.com/RickardPettersson/meshcore-computer-client/releases) has
self-contained packages. **No .NET is needed.** Each package has all three programs, the service installers, the start
scripts, the diagnostic CLI and the guides.

| For | Package |
|---|---|
| Windows 10/11 (64-bit) | `MeshCoreComputerClient-<version>-win-x64.zip` |
| Ubuntu, Debian, Linux Mint, Raspberry Pi OS (64-bit) | `meshcore-computer-client_<version>_amd64.deb` / `_arm64.deb` |
| Other Linux (64-bit, PC or ARM) | `MeshCoreComputerClient-<version>-linux-x64.tar.gz` / `-linux-arm64.tar.gz` |
| Mac (Apple silicon or Intel) | `MeshCoreComputerClient-<version>-osx-arm64.tar.gz` / `-osx-x64.tar.gz` |
| Kubernetes (PC or ARM nodes) | Container images `ghcr.io/rickardpettersson/meshcore-computer-client-api` and `…-web`, tagged with the version; the manifests are in [`deploy/`](deploy) |

## The radio

- A MeshCore companion radio with the **WiFi** or **USB** companion firmware. The **BLE** firmware doesn't work: it
  ignores USB and can't be reached over the network.
- **Tested:** a Heltec V4.3 with the WiFi companion firmware, and the built-in simulator. A LilyGo T-Echo with the BLE
  firmware doesn't work.
- **One client at a time:** the WiFi firmware serves one connection. While the platform uses the radio, don't connect
  the phone app or `meshcore-cli` to it. If something else takes the radio over, the platform waits 2 minutes before
  reconnecting.
- Change LoRa settings only to match your local mesh. With the wrong settings the node goes silent.

## Using the website

1. Open the website. On one computer that's **http://localhost:5080**, or **http://&lt;its IP&gt;:5080** from a phone;
   in a cluster it's your host name. The first visit asks you to create the **Admin** account. With a setup code in the
   API's settings (`MeshCore:SetupCode`, required in a cluster), only someone who knows it can do that.
2. As Admin, add people under **Settings → Users**. Each gets a temporary password and chooses their own at first sign-in.
3. On a phone, tick **Keep me signed in on this device**, and use the browser's **Add to Home Screen**.
4. Under **Device → Node settings**, give your node a short name: it goes in front of every channel message.

Without a public certificate (one computer, two computers), phones use **HTTPS on port 5443** with the platform's own
certificate. Open `/Account/Certificate` on the phone to install it
([SETUP.md](docs/SETUP.md#phones-https-and-install-as-app)).

| Port | What | Reachable from |
|---|---|---|
| 5080 | Website over HTTP (redirects to HTTPS) | your network |
| 5443 | Website over HTTPS | your network |
| 5081 | REST API for your own scripts | the API's computer only |
| 5082 | REST API for the website | the API's computer, or the website's computer over HTTPS |
| 5083 | The API's endpoint for the radio bridge | the bridge's computer over HTTPS (only when you use the bridge) |

In a cluster, the ingress serves the website and the bridge's endpoint over 443, and the ports above stay inside the cluster.

## REST API

`MeshCore.Api` serves the same `/api/v1` routes on two endpoints:

| Endpoint | Address | Who | Sign-in |
|---|---|---|---|
| **Local** | http://127.0.0.1:5081 | your own scripts on the API's computer | a bearer token |
| **Internal** | http://127.0.0.1:5082 | the website | the website password, plus the signed-in user's token |

The local endpoint never listens on the network; `Api:LocalEndpoint:Enabled` = `false` turns it off. A token works only
on the endpoint that issued it. In Development, try every endpoint at http://127.0.0.1:5081/scalar.

```bash
# First run: create the Admin (only works once)
curl -X POST http://127.0.0.1:5081/api/v1/auth/setup -H "content-type: application/json" -d "{\"username\":\"admin\",\"password\":\"choose a long password\"}"
```

- **Sign-in:** send the returned `accessToken` as `Authorization: Bearer <token>`. Later sign-ins use
  `POST /api/v1/auth/token`, at most 10 attempts a minute per address. A token lasts 8 hours, or 30 days with
  `"rememberMe": true` (`Auth:TokenLifetime`, `Auth:RememberedTokenLifetime`). `POST /api/v1/auth/renew` returns a fresh
  one of the same kind.
- **Users** (Admin): `POST /api/v1/users`. Each new user must change their temporary password first.
- **Battery history:** `PUT /api/v1/contacts/{key}/mine`, `GET /api/v1/battery` (my devices),
  `GET /api/v1/battery/{node}?days=7` (`node` = `self` or a public key), `POST /api/v1/battery/check`.
- **Route map:** `GET /api/v1/messages/{id}/route` (each heard copy, its hops resolved to repeaters with positions) and
  `GET /api/v1/contacts/{key}/route`. Messages carry `hasRoute`. For a channel message you sent, the route is its heard
  repeats (`sent: true`).
- **Photos:** `POST /api/v1/images` (multipart: `file`, and optionally `expires` = `1h`/`12h`/`24h`/`72h`/`keep`, else
  the platform's setting) returns `{ url, expiresAt, … }`. `GET /api/v1/images/settings` shows how long photos stay
  online; `PUT` with `{ "defaultExpiry": "24h" }` changes it (Admin).
- **Live updates:** connect a SignalR client to `http://127.0.0.1:5081/api/v1/hub`, with the token as a bearer header,
  or as `?access_token=` for WebSockets. It sends `message` (a new message, a delivery status, or a route heard
  afterwards), `radio`, `contacts` and `channels` events.
- **Health:** `GET /healthz` (anonymous: the state of the radio, the database and the bridge).

## Try it without a radio

The built-in simulator acts like a companion radio, with contacts, channels, nodes that chat now and then, ACKs and the
odd reply. Nothing is transmitted. From a release folder or the repository:

```powershell
.\start-platform.ps1 -Simulator          # Linux and macOS: ./start-platform.sh --simulator
.\start-platform.ps1 -Simulator -Bridge  # the same through the radio bridge
```

## Screenshots

From the built-in simulator.

**Desktop**

![Channel chat on a desktop: messages with sender, hops, signal and the route button; the photo button next to the message box](docs/screenshots/screenshot-chat-desktop.png)

| Dashboard | Contacts | Device |
|---|---|---|
| ![Dashboard with node, battery, contacts, channels and recent chats](docs/screenshots/screenshot-dashboard.png) | ![Contacts with heard nodes to add, type, route, key and actions](docs/screenshots/screenshot-contacts.png) | ![Device page with connection, database, node, hardware and actions such as sending an advert](docs/screenshots/screenshot-device.png) |

| Route map | Heard repeats | Contact map |
|---|---|---|
| ![The route of a received message on a map: the sender, two repeaters in order, and this radio, with the distance of each hop](docs/screenshots/screenshot-route-map.png) | ![Heard repeats of your own channel message: the repeater heard passing it on, one tab per repeat](docs/screenshots/screenshot-heard-repeats.png) | ![Contacts with a location on an OpenStreetMap map, coloured by type](docs/screenshots/screenshot-contact-map.png) |

**Phone**

| Chats | Channel | Private chat |
|---|---|---|
| <img src="docs/screenshots/screenshot-chats-phone.png" alt="Chat list on a phone with unread badges and the bottom tab bar" width="240"> | <img src="docs/screenshots/screenshot-chat-phone.png" alt="Public channel on a phone, with the photo button next to the message box" width="240"> | <img src="docs/screenshots/screenshot-direct-phone.png" alt="Private chat with Alice on a phone, with the delivered tick" width="240"> |

## Documentation

| Guide | What's in it |
|---|---|
| [KUBERNETES.md](docs/KUBERNETES.md) | The recommended setup: the platform in a cluster with Argo CD, and the bridge at home |
| [SETUP.md](docs/SETUP.md) | Every setting, phones and HTTPS, photos, battery history, the route map, the radio bridge, two computers, backups and troubleshooting |
| [Windows](docs/install-windows.md), [Linux](docs/install-linux.md), [macOS](docs/install-macos.md) | Installing a release package and its services, updating and removing it |
| [HELTEC-V4-WIFI.md](docs/HELTEC-V4-WIFI.md) | Building and flashing the WiFi companion firmware on a Heltec V4 |
| [DATABASE.md](docs/DATABASE.md) | SQLite or MySQL, moving your data between them, backups |
| [WEBSITE-PASSWORD.md](docs/WEBSITE-PASSWORD.md) | The password that links the website and the API |
| [RUN-LOCAL.md](docs/RUN-LOCAL.md) | Running the programs in terminal windows, from a release or from source |
| [deploy/argocd/README.md](deploy/argocd/README.md) | The Argo CD Application files |
| [PROTOCOL.md](docs/PROTOCOL.md) | The radio's protocol, for developers |

## Develop

Needs the .NET 10 SDK. From the repository folder:

```powershell
.\start-platform.ps1 -Radio 192.168.1.212:5000   # builds and starts the API and the website, and opens the browser
dotnet test MeshCore.slnx                        # every test; none needs a radio
```

Or by hand, in two terminals, the API first:

```bash
dotnet run --project src/MeshCore.Api -- --MeshCore:Connection=192.168.1.212:5000
dotnet run --project src/MeshCore.Web
```

The API's terminal has a console chat (`/help`). More, including the website password the start script sets up for you,
in [RUN-LOCAL.md](docs/RUN-LOCAL.md).

**Diagnostic CLI**, straight to a radio:

```bash
dotnet run --project tools/MeshCore.Cli -- info --connect 192.168.1.212
```

Its commands are `ports`, `info`, `contacts`, `channels`, `messages`, `listen`, `send`, `send-channel`, `advert` and
`cli`. `cli` runs a command on the radio itself, e.g. `cli get wifi.ip`.

**Database changes:** after a change to the data model (`src/MeshCore.Data`), add a migration for every database, then
check them:

```powershell
./build/add-migration.ps1 <Name>
./build/add-migration.ps1 -Check
```

The data and API tests run on SQLite. To run them on MySQL too, set `MESHCORE_TEST_MYSQL` to a test server's connection
string. Its user creates and drops a database per test. CI does this in its `mysql` job:

```powershell
$env:MESHCORE_TEST_MYSQL = "Server=127.0.0.1;Port=3306;User=root;Password=<test server password>"
./build/test.ps1 tests/MeshCore.Api.Tests
```

**Releases** are built by GitHub Actions ([release.yml](.github/workflows/release.yml)) when a version tag (`v*`) is
pushed. Each package is built and smoke-tested on its own runner. The services are installed, updated and removed
there, and the `.deb` packages are installed and purged. The container images are tested as a pod would run them. On
every change, CI also runs the Kubernetes files in a throwaway cluster. One package by hand:

```powershell
./build/package.ps1 -Version 2.5.0-dev.1 -Runtime linux-arm64   # artifacts/release/*.tar.gz (.zip for Windows)
```

Build macOS packages on a Mac, so they get signed. New screenshots: [build/take-screenshots.cs](build/take-screenshots.cs).

## License

[MIT](LICENSE)
