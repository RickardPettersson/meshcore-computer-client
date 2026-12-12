# Project Status

*Last updated: 2026-12-12 · All 8 phases done (v1.4.0). Phase 9, splitting the app into an API and a website, is in progress.*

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
Phase 9  Split: API + website        ░░░░░░░░░░  in progress (12 of 22 tasks)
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
| 9 | Split: API + website | 🔄 In progress (20/22) | Two apps, `MeshCore.Api` (Web API) and `MeshCore.Web` (MVC), with a link secured by a generated website password, stored encrypted in both programs' settings ([WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md); changed from mutual TLS on 2026-12-11). Plan: [SPLIT-PLAN.md](SPLIT-PLAN.md), tasks: [SPLIT-TASKS.md](SPLIT-TASKS.md). Done: S-01 (shared `MeshCore.Contracts`), S-02 (shared `MeshCore.Hosting` with a reusable certificate issuer), S-03 (architecture test: the website uses only the API), S-04 (sign-in limits per browser, no loopback exemption), S-05 (the `MeshCore.Api` program), S-06 (the `MeshCore.Web` program), S-07 (live updates through the website's relay), S-08 (tests split into `MeshCore.Api.Tests` and `MeshCore.Web.Tests`, plus an end-to-end test over real sockets), S-09 (`MeshCore.Host` removed: the app is the two programs, and the release package has both) and S-10 (`start-platform.ps1`, the website runs while the API is down, Visual Studio profiles; see [RUN-LOCAL.md](RUN-LOCAL.md)) S-11 (secret settings stored encrypted as `enc:v1:` values, `appsettings.Local.json`), S-12 (the API checks the website password on its internal endpoint; tokens valid only on the endpoint that issued them), S-13 (the website and its live-updates relay send the website password, set up with one line; clear pages when it's missing or wrong), S-14 (`start-platform.ps1` sets the password up by itself, `-NewWebsitePassword`; an audit log; request limits on the API), S-15 (the website's port goes on the network only over HTTPS with the API's own certificate, pinned by the website; the scripts' port stays on this computer), S-16 (a security test suite that runs both programs as processes and attacks them over real sockets, on Windows and Linux; tokens are masked in every log), S-19 (start scripts in every package, `start-platform.sh` for Linux and macOS; the release smoke test sets the website password on both sides and loads the sign-in page through the website), S-20 (two services, `meshcore-api` and `meshcore-web`, on Windows, Linux (the `.deb` is back) and macOS, with the website password set up by the installers; install tests on GitHub's Windows, Ubuntu x64/ARM and macOS runners)., S-21 (upgrade from 1.x: `MeshCore.Api import-1x` and the installers bring the database, users, radio setting and the certificate authority phones trust over; tested by upgrading the real 1.4.0 release on all four CI runners, see [UPGRADE-1X.md](UPGRADE-1X.md)). and S-22 (two computers, the API with the radio and the website elsewhere: guide in [SETUP.md](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere), `-Only api` / `-Only web` in the Windows installer, `website-password` / `api-password` in the Linux setup script). Next task: **S-23** (documentation pass) |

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
- **Console chat** in the host app: `/dm`, `/ch`, `/history`, `/contacts`, `/channels`, `/status`, `/sync`.
- **Diagnostic CLI**: `meshcore-cli ports | info | contacts | channels | messages | listen | send | send-channel | advert`.
- **REST API** at `http://127.0.0.1:5081/api/v1`, with the interactive Scalar explorer at `/scalar` (Development).
  - The first Admin is created with `POST /auth/setup`. Admins add users, and each new user must change their temporary password.
  - Users can read and send. Admins also manage users, channels, contacts, the clock and reboot.
- **Status endpoint**: `GET http://127.0.0.1:5081/healthz` (anonymous, state only).
- **Run it for real**: a single-file build for Windows, Linux or Raspberry Pi, HTTPS for phones, daily log files in `data/logs`, and install scripts for a Windows service or systemd unit. See [SETUP.md](SETUP.md).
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
| Heltec V4.3 OLED | Companion WiFi v1.18.0 | TCP 192.168.1.212:5000 | ✅ Info, contacts, channels, messages, listen, host service, takeover backoff, REST API, website at phone and desktop sizes, Phase 7 read-only values (preferences, tuning, contact card, key export available), published single-file exe with HTTPS |
| Built-in simulator | — | in-process | ✅ Live chat end to end, plus every Phase 7 feature: settings, rename, repeater login, status, telemetry, trace, CLI in chat |
| LilyGo T-Echo | Companion **BLE** | USB COM11 | ❌ Not usable: the BLE build ignores USB serial (see PROTOCOL.md) |

Not tested over the air yet: sending a real message and receiving its ACK. The tests cover these with a scripted radio.

## Size of the code base

| Project | Purpose | Files | Lines |
|---|---|---:|---:|
| `src/MeshCore.Protocol` | Byte-level protocol, no I/O | 20 | 1,575 |
| `src/MeshCore.Client` | Transports, client, port discovery | 13 | 1,473 |
| `src/MeshCore.Data` | EF Core + SQLite storage | 3 | 729 |
| `src/MeshCore.Contracts` | Request and response records, names shared by the two programs | 11 | 493 |
| `src/MeshCore.Hosting` | Log files, services, HTTPS certificates, shared by the two programs | 5 | 482 |
| `src/MeshCore.Api` | The API program: radio service, REST API, auth, live hub, images, simulator, console chat | 30 | 3,746 |
| `src/MeshCore.Web` | The website program: pages (C# + Razor) over the API, live-update relay | 52 | 4,358 |
| `tools/MeshCore.Cli` | Diagnostic CLI | 1 | 344 |
| `wwwroot` (own CSS/JS) | Layout, theme, live updates, chat, service worker | 7 | 1,054 |
| **Application code** | | **142** | **14,254** |
| `tests/*` (4 projects) | Unit and integration tests | 38 | 5,352 |
| `docs/` + README | Plan, protocol reference, status | 4 | ~500 |

C# and Razor lines exclude generated EF migrations and the Bootstrap library files.

**307 automated tests**, all passing: 91 protocol, 43 client, 96 API (REST API, sign-in, radio features, live hub,
unread, simulator, images) and 77 website (pages, the live-update relay, HTTPS certificates including a real TLS
handshake, an end-to-end test of both programs over real sockets). None of them need a radio: they use a scripted fake
radio, a local TCP server, in-memory SQLite, and the programs hosted in memory.

## Known gaps and decisions

- **One WiFi client at a time.** This is how the firmware works. The phone app and this app can't both use the radio over WiFi.
- **BLE isn't supported.** USB or WiFi companion firmware is needed. A BLE transport could be added later behind the same `ITransport` interface.
- **Node name is still the default** (`010A2CFB`). It's added in front of every channel message, so it limits channel text to 150 bytes.
  You can now rename it under Device → Node settings.
- **HTTPS uses the app's own certificate authority.** Phones install it once from `/Account/Certificate`, or accept a browser warning. Installing it on a real phone hasn't been tried yet; the chain was verified with a strict TLS client.
- **Installing as an app** (service worker, offline page) needs the HTTPS address on phones. Not yet verified on a real phone.
- **GitHub Actions release** (`.github/workflows/release.yml`) hasn't run on GitHub yet. The same packaging script was run locally, and its zip worked with no .NET available.
- **The service install scripts haven't been run here.** They need Administrator rights (or sudo) and change the system. The app's service support itself is in place (`UseWindowsService`, `UseSystemd`, app-folder paths).
- **Remote repeater features haven't been tried over the air yet.** Your radio knows 6 repeaters and a room server, all with unknown routes. Status, telemetry and login send packets, so they're left for you to try. Trace needs a learned route first.
- **The API and website run in one process.** Phase 9 splits them and secures the link between them; see [SPLIT-TASKS.md](SPLIT-TASKS.md).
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
