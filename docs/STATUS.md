# Project Status

*Last updated: 2026-12-19 · **v2.4.3** also keeps the delivery ticks that arrive while the database is away. **v2.4.2** keeps the API running when its database goes away, without losing incoming messages. **v2.4.1** says why MySQL can't be reached and when a copy didn't switch. **v2.4.0** runs in Kubernetes with Argo CD (Phase 13), with container images on ghcr.io, and keeps the users and sign-in keys in the database. The app is two programs, an API and a website, and an optional radio bridge.*

This page shows how far the project has come: what works today, what has been tested on real hardware,
and what's next. The full design is in [PLAN.md](PLAN.md), and the protocol reference is in [PROTOCOL.md](PROTOCOL.md).

## Progress

```
Phase 1  Protocol library            ██████████  done
Phase 2  Client + transports         ██████████  done
Phase 3  Storage + radio service     ██████████  done
Phase 4  REST API + auth             ██████████  done
Phase 5  Website (MVC BFF)           ██████████  done
Phase 6  Live chat UI                ██████████  done
Phase 7  Advanced radio features     ██████████  done
Phase 8  Polish + packaging          ██████████  done
Phase 9  Split: API + website        ██████████  done (v2.0.0 released)
Phase 10 Route map                   ██████████  done (v2.1.0); R-09 in v2.2.2, R-12 in v2.3.0
Phase 11 Radio bridge                █████████░  v2.2.1 released; B-10 first run done, the owner's own setup left
Phase 12 Database: SQLite or MySQL   █████████░  released in v2.3.0; D-08 done by the owner (fixes in v2.4.1–v2.4.3); D-10 later
Phase 13 Kubernetes                  █████████░  released in v2.4.0; K-10 by the owner
```

| # | Phase | Status | Result |
|---|---|---|---|
| 1 | Protocol library | ✅ Done | Framing, all command/response/push codes, builders and parsers for the core commands |
| 2 | Client + transports | ✅ Done | WiFi (TCP) and USB serial, USB port auto-detect, `meshcore-cli` diagnostic tool |
| 3 | Storage + radio service | ✅ Done | SQLite storage, background connection with reconnect and takeover backoff, sending with ACK tracking, console chat |
| 4 | REST API + auth | ✅ Done | `/api/v1` for the device, contacts, channels and messages; first-run Admin setup; users and roles; JWT with instant revocation; lockout and rate limits; OpenAPI + Scalar |
| 5 | Website | ✅ Done | Responsive Bootstrap 5.3 site (bottom tabs on phones, sidebar on desktop) as an MVC proxy to the API: setup, sign-in, forced password change, dashboard, chats, contacts, channels, device, user admin |
| 6 | Live chat UI | ✅ Done | SignalR live updates, delivery ticks that update by themselves, per-user unread badges, toasts, sending without reload, catch-up after reconnect, PWA manifest + offline page, radio simulator |
| 7 | Advanced features | ✅ Done | Node settings (name, location, LoRa, TX power, tuning, preferences), contact cards (export/import), favourites, rename, heard-nodes list, repeater login/status/telemetry/trace, remote CLI in the chat, private key backup/restore |
| 8 | Polish | ✅ Done | HTTPS for phones (own local CA + site certificate, help page to install it), daily log files, Windows service / systemd, single-file builds for Windows, Linux and Raspberry Pi, setup guide |
| 9 | Split: API + website | ✅ Done, v2.0.0 released | Two programs, `MeshCore.Api` (the radio, database, users and REST API) and `MeshCore.Web` (the website, with no radio or database). The link between them is secured by a generated website password, kept encrypted in both programs' settings, and over the network by HTTPS with the API's own certificate pinned by the website ([WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md)). Two services on Windows, Linux (`.deb`) and macOS, start scripts for console use, upgrade from 1.x ([UPGRADE-1X.md](UPGRADE-1X.md)), two computers ([SETUP.md](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere)), a security test suite, and install tests on four CI runners. Tasks and their results: [SPLIT-TASKS.md](SPLIT-TASKS.md). Released as [v2.0.0](https://github.com/RickardPettersson/meshcore-computer-client/releases/tag/v2.0.0) with all 7 packages. The owner's own 1.4 install is upgraded and running 2.0 against the Heltec. |
| 10 | Route map | ✅ Done, v2.1.0 | Tap a message to see the repeaters it went through on a map ([ROUTE-MAP-PLAN.md](ROUTE-MAP-PLAN.md)). Done: R-01 (the radio's raw packets with their paths are read), R-02 (channel copies decrypted, so they match their message exactly), R-03 (the simulator hears its messages with routes through its repeaters), R-04 (known nodes and their positions kept across restarts), R-05 (heard copies linked to their messages, routes stored for 90 days), R-06 (hashes turned into repeaters, shared ones settled by geography), R-07 (message and contact routes in the REST API), R-08 (the route map on the website), R-11 (docs: the route map in SETUP and README), R-10 (checked on the owner's own install: 42 of 46 channel messages got routes, every hop a known repeater). Since 2.1: R-09 (heard repeats: the repeaters heard passing on your own channel messages, released in v2.2.2). Then R-12 (repeaters that aren't contacts placed from their overheard, signature-checked adverts; released in v2.3.0) |
| 11 | Radio bridge | 🔄 In progress (10/11) | A small program next to the radio, so the API can run on another computer ([BRIDGE-PLAN.md](BRIDGE-PLAN.md)). Done: B-01 (the simulator in its own library, so the bridge can run it), B-02 (the link protocol), B-03 (the bridge program), B-04 (the API's bridge endpoint and password), B-05 (the API using the radio through the bridge; the whole suite passes that way), B-06 (the bridge's password command, encrypted settings and certificate pinning), B-07 (the security suite attacks the bridge endpoint over real sockets), B-08 (`start-platform -Bridge`: all three programs on one computer), B-09 (service installers for the bridge on Windows, Linux and macOS, and `bridge/` in releases), B-11 (the guide: SETUP's "Radio bridge" section, the link in PROTOCOL, the install guides). Left: **B-10** (hands-on with the Heltec through the bridge), first run done (link, handshake and live commands through the bridge with the Heltec); traffic and recovery left for the owner's own setup on [v2.2.1](https://github.com/RickardPettersson/meshcore-computer-client/releases/tag/v2.2.1) |
| 12 | Database: SQLite or MySQL | 🔄 In progress (9/10) | The API stores its data in SQLite (as today) or MySQL, chosen in the settings, with a command to copy between them ([DATABASE-PLAN.md](DATABASE-PLAN.md)). Done: D-01 (the `Database` settings, the password kept encrypted, clear refusals, and the API starting while its database is down: retries, 503 and `/healthz`) and D-02 (the model without a provider, SQLite and its migrations in their own project, `build/add-migration.ps1`) D-03 (MySQL with Oracle's provider) D-04 (the API tests and a parity test on MySQL 8.4 in CI) D-05 (`migrate-database`: the copy between databases, either way, checked row by row) D-06 (`--self-check` tries the database; Admins see it on the Device page) D-07 (the move in the service scripts, tested in CI to MySQL and back) and D-09 (the guide, [DATABASE.md](DATABASE.md)); D-08 (the owner's own data moved to MySQL, 2026-12-16); D-10 (SQL Server) is for later |
| 13 | Kubernetes | 🔄 In progress (9/10) | The API and website in a cluster with Argo CD, the radio at home with the bridge: the files into the database, container images with each release, example Argo CD files and a deployment guide ([KUBERNETES-PLAN.md](KUBERNETES-PLAN.md)). Done: K-01 (the users in the database, moved in from `appsettings.auth.json` on the first start), K-02 (the sign-in keys in the database, the website's through the API, optional key certificate), K-03 (container mode, the website's `/healthz`, the setup code for the first Admin), K-04 (the two container images, built and tested in CI on PC and ARM, not published yet); K-05 (the release publishes them to ghcr.io, PC and ARM in one tag; checked with v2.4.0-beta.3), K-06 (the bridge trusts a public certificate or a cluster's own authority), K-07 (Kustomize manifests, optional MySQL, Argo CD Applications, checked by a kind cluster in CI), K-08 (CI runs it all in a kind cluster: setup code, bridge through the ingress, API pod restart), K-09 (docs/KUBERNETES.md and the 2.4.0 release notes, every command run in CI, Argo CD included). |

**Since the 8 phases:** Windows releases built by GitHub Actions (no .NET needed), CI with test failures as annotations,
the Heltec V4 WiFi guide, tap a channel sender to message them privately (with a help page for senders who aren't contacts yet),
photo sharing (shrink, strip EXIF/GPS, upload to Litterbox/Catbox and send the short link), clickable links in messages,
battery % next to volts, an hourly battery history with graphs for this radio and contacts marked "my device",
the app version in the menu, a "Loading…" screen, muted chats and a contact map (v1.4.0).

## What works today

- **Connect to a radio** over WiFi (`192.168.1.212:5000`) or USB (`COM11`, or auto-detect).
  - Reconnects by itself when the link drops.
  - If another app takes the WiFi radio over, it waits 2 minutes instead of fighting for the connection.
- **Startup with the radio**: reads node and device info, sets the radio's clock, and syncs contacts and channels.
- **Receive messages**, direct and channel. Each one is stored in SQLite before the next is fetched.
  Signal strength and hop count are recorded.
- **Send messages**, direct and channel, with the length checked up front.
  - Direct messages are marked Delivered when the recipient's ACK arrives, or NotConfirmed when it doesn't come in time.
- **Two programs**: `MeshCore.Api` holds the radio and serves the REST API; `MeshCore.Web` is the website and calls the API.
  - On one computer: `start-platform.ps1` / `start-platform.sh` (console apps, see [RUN-LOCAL.md](RUN-LOCAL.md)), or two
    services, `meshcore-api` and `meshcore-web`, installed by the Windows, Linux and macOS installers.
  - On two computers: the API next to the radio, the website elsewhere, over HTTPS (see [SETUP.md](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere)).
  - The website password links them. Installers and start scripts set it up; it's stored encrypted (`enc:v1:`).
  - Upgrading from 1.x brings messages, users, the radio setting and the certificate phones trust over.
- **Console chat** in the API's window: `/dm`, `/ch`, `/history`, `/contacts`, `/channels`, `/status`, `/sync`.
- **Diagnostic CLI**: `meshcore-cli ports | info | contacts | channels | messages | listen | send | send-channel | advert`.
- **REST API** for your own scripts at `http://127.0.0.1:5081/api/v1` (the website uses its own endpoint, 5082), with the interactive Scalar explorer at `/scalar` (Development).
  - The first Admin is created with `POST /auth/setup`. Admins add users, and each new user must change their temporary password.
  - Users can read and send. Admins also manage users, channels, contacts, the clock and reboot.
- **Status endpoint**: `GET http://127.0.0.1:5081/healthz` (anonymous, state only).
- **Run it for real**: self-contained packages for Windows, Linux (`.deb` and `.tar.gz`, x64 and Raspberry Pi) and macOS (Apple silicon and Intel), HTTPS for phones, daily log files and an audit log, and service installers. See [SETUP.md](SETUP.md).
- **Website** at `http://<this computer>:5080` for phone and desktop browsers, with **live chat**:
  - New messages appear in the open chat without reloading, and delivery ticks go from ✓ to ✓✓ by themselves.
  - Unread badges are per user, and toasts appear for messages in other chats.
- **Node settings** (Admin): name, location, LoRa settings (with warnings), TX power, tuning, preferences, and private key backup and restore.
- **Contacts**: details page, favourite, rename, share nearby, export and import contact cards, and a "heard nodes" list to add from.
- **Repeaters and room servers**: log in (guest or admin), status (battery, noise, packet counts, uptime), telemetry, and route trace with SNR per hop. Admins can send remote CLI commands from the chat, and the replies appear live.
- **Radio simulator** (`MeshCore:Connection = "simulator"`): pretend contacts and channels that chat, ACK and reply, for demos and development without transmitting.
  - First visit: create the Admin. Admins add users under Settings → Users.
  - Pages: dashboard, chats (read and send), contacts, channels (add, edit, share key), device (adverts, clock, reboot), light/dark theme.

## Tested on real hardware

| Device | Firmware | Link | Result |
|---|---|---|---|
| Heltec V4.3 OLED | Companion WiFi v1.18.0 | TCP 192.168.1.212:5000 | ✅ With 1.x: info, contacts, channels, messages, listen, host service, takeover backoff, REST API, website at phone and desktop sizes, Phase 7 read-only values (preferences, tuning, contact card, key export available), published single-file exe with HTTPS. **2.0** (2026-12-12): the owner's 1.4 install upgraded, connected, receiving messages, website and sign-in working. |
| Built-in simulator | — | in-process | ✅ Live chat end to end, plus every Phase 7 feature: settings, rename, repeater login, status, telemetry, trace, CLI in chat. 2.0: both programs, the website password, two folders on HTTPS with a pinned certificate, and the 1.x import with a copy of real 1.4 data |
| LilyGo T-Echo | Companion **BLE** | USB COM11 | ❌ Not usable: the BLE build ignores USB serial (see PROTOCOL.md) |

Not tested over the air yet: sending a real message and receiving its ACK. The tests cover these with a scripted radio.

## Size of the code base

| Project | Purpose | Files | Lines |
|---|---|---:|---:|
| `src/MeshCore.Protocol` | Byte-level protocol, no I/O | 20 | 1,575 |
| `src/MeshCore.Client` | Transports, client, port discovery | 13 | 1,473 |
| `src/MeshCore.Data` | EF Core model and store, no database provider | 5 | 1,237 |
| `src/MeshCore.Data.Sqlite` | SQLite: the provider setup (migrations not counted) | 1 | 69 |
| `src/MeshCore.Data.MySql` | MySQL: the provider setup (migrations not counted) | 1 | 111 |
| `src/MeshCore.Contracts` | Request and response records, names shared by the two programs | 11 | 537 |
| `src/MeshCore.Hosting` | Log files, services, settings encryption, HTTPS certificates, shared by the two programs | 9 | 1,042 |
| `src/MeshCore.Api` | The API program: radio service, REST API, auth, website password, live hub, images, simulator, console chat, 1.x import | 34 | 4,896 |
| `src/MeshCore.Web` | The website program: pages (C# + Razor) over the API, live-update relay, website password | 53 | 5,001 |
| `tools/MeshCore.Cli` | Diagnostic CLI | 1 | 344 |
| `wwwroot` (own CSS/JS) | Layout, theme, live updates, chat, service worker | 7 | 1,054 |
| **Application code** | | **151** | **16,651** |
| Scripts | Service installers, systemd units, `.deb` scripts, start scripts, build and install tests | 16 | 2,383 |
| `tests/*` (5 projects) | Unit, integration and security tests | 49 | 7,608 |
| `docs/` + README | Guides, plan, protocol reference, status, split tasks | 14 | 3,423 |

C# and Razor lines exclude generated EF migrations and the Bootstrap library files.

**418 automated tests**, all passing: 91 protocol, 43 client, 157 API (REST API, sign-in, the website password and its
endpoint rules, radio features, live hub, unread, simulator, images, 1.x import), 97 website (pages, the live-update
relay, the website password, HTTPS certificates including a real TLS handshake, an end-to-end test of both programs
over real sockets) and 30 security (the built programs started as processes and attacked over real sockets, on Windows
and Linux). None of them need a radio: they use a scripted fake radio, a local TCP server, in-memory SQLite, and the
simulator. On top of that, CI installs, updates, upgrades from 1.4.0 and removes the services on four runners.

## Known gaps and decisions

- **One WiFi client at a time.** This is how the firmware works. The phone app and this app can't both use the radio over WiFi.
- **BLE isn't supported.** USB or WiFi companion firmware is needed. A BLE transport could be added later behind the same `ITransport` interface.
- **Node name is still the default** (`010A2CFB`). It's added in front of every channel message, so it limits channel text to 150 bytes.
  You can now rename it under Device → Node settings.
- **HTTPS uses the app's own certificate authority.** Phones install it once from `/Account/Certificate`, or accept a browser warning. Installing it on a real phone hasn't been tried yet; the chain was verified with a strict TLS client.
- **Installing as an app** (service worker, offline page) needs the HTTPS address on phones. Not yet verified on a real phone.
- **The service installers have run on CI runners only** (Windows, Ubuntu x64 and ARM, macOS), on every push: install, update, upgrade from 1.4.0 and uninstall. Not yet on a home computer or a physical Raspberry Pi. Intel Macs: built and smoke-tested, but no install test.
- **Two computers** were tested with both halves on one machine (loopback, and a CI runner playing both sides), not on two real machines.
- **Remote repeater features haven't been tried over the air yet.** Your radio knows 6 repeaters and a room server, all with unknown routes. Status, telemetry and login send packets, so they're left for you to try. Trace needs a learned route first.
- **Live connections stay open after a user is disabled** until they reload. API calls are refused immediately; the open SignalR connection only carries notifications.

## History

| Commit | Phase |
|---|---|
| `5ec733e` | Phase 1: protocol library |
| `9795be4` | Phase 2: client with WiFi (TCP) and USB serial transports |
| `90282e5` | Phase 3: SQLite storage, radio connection service and console chat |
| `1b9915d` | Phase 4: REST API, authentication and user management |
| `1219178` | Phase 5: responsive website (MVC BFF) |
| `a0af635` | Phase 6: live chat, unread markers, PWA, simulator |
| `9e90531` | Phase 7: node settings, contacts, repeaters, identity |
| `5f76a00` | Phase 8: HTTPS, logging, services, single-file builds, setup guide |
| `5f76a00`…now | Phase 9: two programs, website password, two services, 1.x upgrade, two computers ([SPLIT-TASKS.md](SPLIT-TASKS.md) lists each task's commits) |
