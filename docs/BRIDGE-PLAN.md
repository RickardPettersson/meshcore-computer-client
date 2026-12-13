# Plan: a radio bridge, so the API can run anywhere (Phase 11)

*Written 2026-12-12 · Status: agreed (§9), in progress (B-01 to B-09 and B-11 done; B-10's first run done, the owner sets it up on their own install next) · Comes after the route map ([ROUTE-MAP-PLAN.md](ROUTE-MAP-PLAN.md))*

**Goal:** run the API and the website in a Kubernetes cluster on another network, while only a small program stays
next to the radio. That program owns the TCP (or USB) connection to the companion. The API keeps everything else: the
protocol, the database, the users and the REST API.

**This plan covers the first step:** split the radio connection into its own program, still run on your own network
on one, two or three computers, secured the same way as the link between the website and the API.

**Order:** route map (Phase 10) → this bridge (Phase 11) → SQLite or MySQL ([DATABASE-PLAN.md](DATABASE-PLAN.md),
Phase 12) → Kubernetes (Phase 13, its own plan). §8 lists what Kubernetes will need, so nothing in this step blocks it.

## 1. Names

| Program | Name | What it does |
|---|---|---|
| **New** | **`MeshCore.Bridge`**, "the radio bridge" | Holds the connection to the companion (WiFi/TCP, USB or the simulator) and passes frames between it and the API. No database, no users, no website. |
| Today's API | **`MeshCore.Api`**, unchanged | Protocol, radio logic, SQLite, users, REST API and live hub. |
| Website | `MeshCore.Web`, unchanged | — |

**Why not rename the API to "Platform API":** the name is in the service names (`meshcore-api`), settings paths,
installers, the `.deb`, the 1.x upgrade, CI and every guide. Renaming touches all of them and adds an upgrade step for
everyone, without changing what the program does. The guides can still call the three parts *radio bridge*, *API* and
*website*. If you'd still like the rename, it's best done as its own task, before the bridge ships (§9, question 1).

## 2. Where to cut: a transport at a distance

The API reaches the radio only through `ITransport` (`MeshCore.Client/Transport`): `OpenAsync`, `SendAsync(frame)`,
and a stream of received `Frames`. TCP, USB serial and the simulator are all `ITransport`s. The bridge becomes one
more, at a distance:

```
companion ──TCP 5000 / USB──► MeshCore.Bridge ══ WebSocket over HTTPS, bridge password ══► MeshCore.Api ──► SQLite
                              (TcpTransport,       (frames, radio state, ping)              (RemoteTransport →
                               SerialTransport,                                              MeshCoreClient, MeshRadio,
                               simulator)                                                    everything as today)
```

- **The API is unchanged above the transport.** A new `RemoteTransport` replaces `TcpTransport` when
  `MeshCore:Connection` is `bridge`. The protocol, handshake, reconnect logic, takeover backoff, message sync, route
  map and REST API all stay as they are.
- **The bridge is small** and has no protocol knowledge beyond framing. It reuses `MeshCore.Client`'s transports,
  endpoint parsing and USB auto-detect, and `MeshCore.Hosting` for services, logs, settings encryption and certificates.
- **Why not a "smart" bridge** with its own API for messages and contacts: it would duplicate `MeshRadio`, need its
  own storage and versioning, and every new radio feature would have to be built twice.

**Who connects to whom: the bridge dials out to the API.** The bridge opens the connection, like a VPN client, and
the API only listens:
- **No open port next to the radio.** At home this means no port forwarding and no inbound firewall rule, which
  matters once the API is in a cluster on another network.
- **WebSocket over HTTPS** passes Kubernetes ingress controllers and reverse proxies as ordinary HTTPS. A raw TCP port
  would need a load balancer of its own.
- **On your own network** it works the same way: the API listens on a new port, **5083**, opened only for the bridge's
  address.

## 3. The link

**Endpoint:** `wss://<api>:5083/bridge/v1/link` (`Kestrel:Endpoints:Bridge:Url`, default `http://127.0.0.1:5083`). The
rules are the same as the website's endpoint (5082):
- **Plain HTTP is allowed only on 127.0.0.1.** Anything else must be HTTPS, or the API refuses to start.
- **Over HTTPS** the API uses its own certificate (the same one as 5082), and the bridge pins its SHA-256 thumbprint.
- **One bridge at a time.** A second connection is refused and recorded in the audit log.

**Messages** are binary WebSocket messages, each with a 1-byte type:

| Type | From | Contents |
|---|---|---|
| `hello` | bridge | link version, bridge version and name, the radio's description (`192.168.1.212:5000`, `COM11`) |
| `open` / `close` | API | open or close the radio connection (what `ITransport.OpenAsync` / dispose do today) |
| `radio-state` | bridge | opened, closed with reason (refused, dropped, taken over by another client) |
| `frame` | both | one companion frame, plus the time the bridge received it from the radio (the route map matches by time) |
| `refused` | bridge | a command the bridge won't pass to the radio (§9, decision 4), with its code |
| `ping` / `pong` | both | every 15 s; three missed means the link is down |

**When the link drops:** the API sees its transport close, exactly as if the radio's TCP connection dropped, and its
usual reconnect logic takes over. The bridge closes the radio connection when the link drops, so the API always starts
a clean session. (Picking up a session after a short network drop comes with the Kubernetes step, §8.)

**Timeouts:** each command's answer timeout (about 5 s) gets the measured round-trip time of the link added to it, so a
slow link isn't mistaken for a silent radio.

## 4. Security: the same model as the website password

The link carries complete control of the radio: messages, contacts, settings, the private key export and factory
reset. So it's protected at least as well as the website's link.

| | Website ↔ API (today) | Bridge ↔ API (new) |
|---|---|---|
| Secret | the website password | **the bridge password**: 256 random bits, its own, separate from the website's |
| Sent as | `Authorization: Basic` on every request | `Authorization: Basic` on the WebSocket upgrade |
| Stored | encrypted (`enc:v1:`) in both `appsettings.json` | encrypted in both: `Api:Bridge:Password` and `Bridge:Api:Password` |
| Made by | `MeshCore.Api website-password` | `MeshCore.Api bridge-password` (shows the password and the thumbprint once) |
| Given with | `MeshCore.Web api-password [--thumbprint]` | `MeshCore.Bridge api-password [--thumbprint] [--check]` |
| Over the network | HTTPS with the API's own certificate, pinned | the same |
| Wrong guesses | 5 from one address in a minute block it for 5 minutes, audit log | the same |
| Firewall | 5082 only from the website's address | 5083 only from the bridge's address |

- **The two passwords are separate**, so a leaked website password can't take over the radio, and the reverse.
- **The bridge never listens on the network**, so nothing at the radio's site can be attacked from outside.
- **Carrying the password** works as in the two-computer guide: typed or pasted into the prompt, never sent by mail or
  chat.

## 5. Layouts it supports

| Layout | Computers | Radio connection |
|---|---|---|
| **A. All in one** (today, stays the default) | 1: API + website | the API connects to the radio directly: `MeshCore:Connection = 192.168.1.212:5000` |
| **B. Bridge by the radio** | 2: bridge · API + website | `MeshCore:Connection = bridge`; the bridge has `Bridge:Radio:Connection` |
| **C. Three computers** | 3: bridge · API · website | as B, plus the two-computer website setup |
| **D. Three programs on one computer** | 1 | for testing; `start-platform.ps1 -Bridge` |

The default stays **A**, with no third program to run when you don't need one.

A bridge can also serve a **USB radio** on a Raspberry Pi with the API elsewhere.

## 6. Running the bridge

- **As a console app:** `MeshCore.Bridge`, showing the link state and the radio state.
- **As a service:**
  - Windows: `meshcore-bridge`, under its own `NT SERVICE` account, via `install-windows-service.ps1 -Only bridge`;
  - Linux: a third systemd unit in the `.deb`, off until you choose it;
  - macOS: a LaunchAgent.
- **Settings** (`bridge/appsettings.json`): `Bridge:Radio:Connection`, `Bridge:ApiUrl`, `Bridge:Api:Password`,
  `Bridge:Api:CertificateThumbprint`, `Bridge:Name`, `Bridge:AllowCommands` (empty: factory reset and private key
  export/import refused, §9).
- **Status:** `MeshCore.Bridge --status` prints the link state, the radio state and the last error. The API's
  Device page and `/healthz` show "radio via bridge *name*", with the bridge's state.

## 7. Tasks (local, one to three computers)

| # | Task | Done when |
|---|---|---|
| B-01 ✅ (`f2e5085`) | Move `SimulatedRadio` from `MeshCore.Api` to `MeshCore.Client` (or a small `MeshCore.Simulator` library), so the bridge can run it | The API's tests pass unchanged; the simulator has no ASP.NET dependency |
| B-02 ✅ (`faeec09`) | Link protocol in a shared library (`MeshCore.Contracts` or a new `MeshCore.Link`): message types, framing, version check | Unit tests: round trip for every message, an unknown type and a newer version are refused |
| B-03 ✅ (`ad981b8`) | `MeshCore.Bridge` program: radio connection (TCP, USB with auto-detect, simulator), the outbound WebSocket with reconnect and backoff, ping, `--status`, `--self-check`; refuses factory reset and private key export/import unless `Bridge:AllowCommands` lists them | Console bridge with the simulator connects to a test endpoint and passes frames both ways; a refused command gets a `refused` message and never reaches the radio |
| B-04 ✅ (`9030dbf`) | API: the `Bridge` endpoint (5083) with the same binding rules as 5082, the bridge password (`bridge-password`, encrypted settings, lockout, audit), one bridge at a time | API tests: wrong password, a second bridge, plain HTTP beyond loopback refused |
| B-05 ✅ (`d071be1`) | API: `RemoteTransport` and `MeshCore:Connection = bridge`, the RTT added to timeouts, bridge state on the Device page and `/healthz`; a command refused by the bridge becomes a clear 403/501 with "turned off at the radio bridge" on the website | The whole API test suite passes with the simulator *behind a bridge*; the radio state shows "via bridge" |
| B-06 ✅ (`4ac754f`) | Bridge: `api-password [--stdin] [--thumbprint] [--check]`, encrypted settings, the pinned certificate | Wrong thumbprint: the bridge sends nothing and says which thumbprint the API has |
| B-07 ✅ (`7233a35`) | Security suite: the bridge endpoint attacked over real sockets (guessing, no TLS beyond loopback, oversized frames, a slow client) | Runs in CI on Windows and Linux |
| B-08 ✅ (`9d2f470`) | `start-platform.ps1 -Bridge` / `start-platform.sh --bridge`: all three programs on one computer, both passwords set up | Layout D starts with one command; the sign-in page and a simulator message work |
| B-09 ✅ (`ba254e8`) | Service installers: `-Only bridge`, plus `-BridgeAddress` on `-Only api` (firewall 5083 for that address only); Linux `meshcore-bridge` unit and `configure-services.sh bridge-password` / `bridge-api-password`; macOS LaunchAgent; the release package gains `bridge/` | Install tests in CI: API and bridge on one runner as layout B, with the bridge's password and thumbprint |
| B-10 | Hands-on with the Heltec: the bridge on this PC, the API and website in a second folder, then on two computers | Real messages and the route map work through the bridge; pulling the network cable recovers by itself |
| B-11 ✅ (`529d983`) | Docs: a "Radio bridge" section in SETUP (layouts B–D, firewall, passwords), PLAN, PROTOCOL (the link), STATUS, install guides | — |

### Results

**B-01** (`f2e5085`):
- The simulator (`SimulatedRadio`, `SimulatorEndpoint`) is now its own library, `MeshCore.Simulator`. It references only
  `MeshCore.Client` and, through it, the protocol: no ASP.NET.
- The API uses it for `MeshCore:Connection = simulator`, as before. The website's architecture test forbids it.
- 1 new test pins the references. All 494 tests pass.

**B-02** (`faeec09`):
- A new library, `MeshCore.Link`, with no dependencies, holds the link messages of §3 and their binary layout
  (`LinkCodec`): `type (1) · body`, little-endian integers, texts as `length (1) · UTF-8`.
- **Version:** link version 1, sent in `hello`. A newer version is refused before the rest is read, with a message
  saying which side needs updating.
- **Reading never throws.** It refuses with the reason:
  - an unknown type, a message cut short or with bytes left over;
  - an unknown state or reason, or text that isn't UTF-8;
  - a frame time outside 1970–9999;
  - anything over the limits: frames 1–1,024 bytes, texts 255, messages 1,033.
- Frames carry the time the bridge got them from the radio, for the route map.
- 38 tests in a new `MeshCore.Link.Tests`:
  - a round trip for every message, with every type covered, and pinned bytes;
  - newer and older versions, unknown types, 14 malformed messages and the size limits;
  - 20,000 random inputs that never throw and re-encode to the same bytes. This one found a frame time out of range
    that threw.
- All 532 tests pass.

**B-03** (`ad981b8`):
- **A new console program, `MeshCore.Bridge`.** It holds the radio connection: WiFi/TCP, USB (named or found by
  itself) or the simulator. It dials out to the API's bridge endpoint over a WebSocket, sending the bridge password
  as HTTP Basic.
- **The link (`LinkSession`):**
  - It says hello, then opens and closes the radio when the API asks.
  - It passes frames both ways. Each frame from the radio carries the time the bridge got it.
  - It reports the radio opened, refused, dropped or taken over. A clean close from a WiFi radio counts as taken over,
    as the API already treats it.
  - It pings every 15 s; 3 intervals without an answer end the link.
  - When the link ends, the radio closes, so the API always starts a clean session.
  - A message it can't read, a text message or anything over 1,033 bytes ends the link with the matching WebSocket
    close status.
  - It ends a link by draining its sends and then closing properly. Cancelling a pending WebSocket receive would cut
    the connection without a close, which a test caught.
- **Refused commands:** factory reset (51) and private key export (23) and import (24) get a `refused` message and
  never reach the radio, unless `Bridge:AllowCommands` names them. The log names the command, never the frame.
- **Reconnecting:** after 1, 2, 5, 10 and 30 s, then 30 s again, and back to 1 s after a link that lasted a minute. It
  says why in plain words: a wrong password, a blocked address, a bridge already connected, or the API unreachable.
- **Settings are checked at start:** a valid radio address; plain `ws://`/`http://` only to this computer (anything
  else would send the password unencrypted); a password set; only known names in `AllowCommands`.
- **`--status`** prints what the running bridge saves to `data/status.json`: the link, the radio, the last error, and
  whether the process still runs. **`--self-check`** checks a published build: serial ports, the link messages and the
  simulator answering.
- **Tests:** 28 in `MeshCore.Bridge.Tests`, against a stand-in API endpoint over real WebSockets on 127.0.0.1:
  - frames both ways with the simulator;
  - the three refused commands, and an allowed one getting through;
  - the radio dropped, taken over or unreachable;
  - a link drop and the redial, pings and a silent API;
  - unreadable and oversized messages, and a wrong password;
  - plus the guard, the settings, the status file and the self-check.
- All 560 tests pass; the bridge tests passed 8 runs in a row in Release.
- Not yet: the password command and certificate pinning (B-06), and the API's side of the link (B-04, B-05).

**B-04** (`9030dbf`):
- **The bridge endpoint** (`Kestrel:Endpoints:Bridge:Url`, e.g. `http://127.0.0.1:5083`) is listened on only when set,
  so layout A is unchanged. B-05 turns it on by itself with `MeshCore:Connection = bridge`.
  - It serves nothing but the WebSocket `/bridge/v1/link`, and `/bridge` exists on no other endpoint.
  - The binding rule is the website endpoint's: plain HTTP only on this computer, otherwise HTTPS with the API's own
    certificate (the same one, with the bridge endpoint's host on it too), or the API refuses to start.
- **The bridge password** (`Api:Bridge:Password`):
  - encrypted in the settings like the website password, at least 32 characters, and never the same as the
    website's;
  - sent as HTTP Basic (user `bridge`) on the upgrade and compared in constant time;
  - 5 wrong ones from an address in a minute block it for 5 minutes, counted apart from the website's;
  - refusals and blocks go to the audit log, and there's no `WWW-Authenticate`, so a browser never shows a sign-in box.
- **One bridge at a time:** a second gets 409, with an audit line naming both addresses. A link must say hello within
  10 s, and a bridge with a newer link version is told to update the API. Each link, its end and the reason go to the
  audit log.
- **`MeshCore.Api bridge-password [--quiet] [--file] [--status] [--thumbprint]`** makes the password, stores it
  encrypted and prints it once, with the thumbprint when the bridge endpoint uses HTTPS.
- **Shared link code:** the WebSocket handling (size limit, pings with the round trip, a clean close) moved into
  `MeshCore.Link` as `LinkChannel`, used by both the bridge and the API. Stopping either program now ends the link with
  a proper close instead of cutting the socket.
- **Tests:** 18 API tests:
  - linking and pings;
  - wrong, missing and website passwords, and the lockout;
  - a second bridge, no hello, and a newer version;
  - only the link on 5083, and the link nowhere else;
  - no password set, the binding rules, the password rules, the certificate names and the command.

  Plus a bridge test for a clean stop. All 579 tests pass.
- **By hand:** the real API (bridge endpoint on 127.0.0.1:25083) and the real bridge with the simulator linked. The
  audit log showed the link, its end and a wrong password refused, and the bridge said why in plain words.

**B-05** (`d071be1`):
- **`RemoteTransport`** carries the radio over the bridge link. Everything above the transport is unchanged.
  - Opening asks the bridge to open the radio. It waits up to 10 s for a bridge to link (`MeshCore:WaitForBridge`),
    then 30 s for the radio.
  - Frames pass both ways. The session ends when the bridge reports the radio closed or the link drops, as a TCP
    connection would.
  - A radio taken over at the bridge ends the same way as a WiFi radio's (`EndOfStreamException`), so the API backs off
    exactly as before.
- **`MeshCore:Connection = bridge`** turns the bridge endpoint on: `127.0.0.1:5083` unless
  `Kestrel:Endpoints:Bridge:Url` says otherwise.
- **The client library:**
  - A transport with a link in front of the radio (`ITransportLatency`) adds the link's measured round trip to every
    command's timeout.
  - A command refused in front of the radio (`ICommandRefusingTransport`) fails at once with
    `MeshCoreRefusedException` instead of waiting for a timeout.
- **Refused commands:** the API answers 403 "Turned off at the radio bridge", with a detail saying how to allow the
  command (`Bridge:AllowCommands`). The website shows that message on the node settings page instead of "access
  denied".
- **Status:**
  - `GET /api/v1/device` gains a `Bridge` section in bridge mode: linked or not, name, version, address, its radio,
    since when, and the round trip. The Device page shows it.
  - `/healthz` adds `Linked` or `NotLinked`, without names, since it needs no sign-in.
- **The whole suite behind a bridge:** the test factories can put the test radio behind a real bridge link: the
  bridge's `LinkSession` and the API's `BridgeLinkHost` over a loopback WebSocket.
  - With `MESHCORE_TESTS_VIA_BRIDGE=1`, the whole API suite (220) and website suite (100) pass that way, and a new CI
    job (`via-bridge`) runs them so.
  - 7 new tests:
    - the bridge in the device API and `/healthz`, and no bridge section without one;
    - a refused command as a quick 403, with the session carrying on;
    - a takeover backing off;
    - the website's message;
    - the client's timeout allowance and refusal.
- **By hand:** the real API in bridge mode, with the real bridge running the simulator. `/healthz` went from
  `Connecting`/`NotLinked` to `Connected`/`Linked`, and back to retrying when the bridge was killed.
- **Not done:** the API still timestamps frames when they arrive rather than using the bridge's receive time. The
  link adds milliseconds, against the route map's 30 s matching window. Worth revisiting with the Kestrel step's
  buffering (§8).
- All 586 tests pass.

**B-06** (`4ac754f`):
- **`MeshCore.Bridge api-password [--stdin] [--check] [--thumbprint <it>] [--file <settings>] | --status`**, like the
  website's command. It stores the bridge password from `MeshCore.Api bridge-password` encrypted (`enc:v1:`) in the
  bridge's settings, and the API's certificate thumbprint with it.
  - On one computer: `MeshCore.Api bridge-password --quiet | MeshCore.Bridge api-password --stdin`.
  - `--check` asks the API without linking: a plain HTTPS request with the password. The API answers "WebSocket
    required" (400) only after accepting the password, so a running bridge's link isn't disturbed and nothing in the
    audit log looks like a failed link.
- **At startup** a plain `Bridge:Api:Password` in `appsettings.json` is encrypted in place, and an `enc:v1:` one is
  decrypted, as the API and website do. The password must look like one: 32+ characters, no spaces.
- **`Bridge:Api:CertificateThumbprint`** pins the API's own certificate, as the website does: only that certificate is
  accepted.
  - TLS fails before anything is sent, and the bridge says which thumbprint the API has and how to check it.
  - Without a pin the normal checks apply, and a refused certificate is still reported with its thumbprint.
- **New library `MeshCore.Settings`**, without the ASP.NET framework, so the self-contained bridge stays small.
  - Moved from `MeshCore.Hosting` unchanged, in the same namespace: the settings-file writer, the protector and key
    ring, and the password status check. The startup encryption moved too, now for any host builder.
  - Added: the thumbprint helpers, which the website's pin now uses too.
- **Tests (10):**
  - the password stored encrypted, with the file's comments kept, and `--status`;
  - bad passwords and thumbprints refused, with nothing saved;
  - the startup encryption;
  - a wrong thumbprint sends nothing (no request reaches the HTTPS test API) and names the API's;
  - no thumbprint against the API's own certificate;
  - linking over HTTPS with the right thumbprint, and `--check`.
- **By hand:**
  - The real API served its bridge endpoint over HTTPS. Its `bridge-password --quiet` was piped into the bridge's
    `api-password --stdin --thumbprint`.
  - A wrong thumbprint: the bridge said so and named the API's, and the API's audit log has no trace of the attempt.
  - The right one: linked, and `/healthz` showed `Connected`/`Linked`.
- All 596 tests pass.

**B-07** (`7233a35`):
- **Setup:** the real API runs as its own process, with `MeshCore:Connection = bridge` and its bridge endpoint on
  loopback (short hello and ping times). Attacks come over real sockets from other 127.x addresses.
- **11 new tests:**
  - **Guessing:**
    - Five wrong passwords from one address block it: 429, also for a WebSocket, even with the right password.
    - Another address isn't blocked.
    - The website password still works from the blocked address, so the two lockouts are separate.
    - The audit log has each refusal and the block. No guess or password appears in any log, and the password is
      encrypted in the settings file on start.
  - **No password:** nothing takes the slot (401 for a plain request and for a WebSocket).
  - **Oversized messages** (64 KiB after the hello, 16 MiB in pieces before it) end the link with `MessageTooBig`
    long before the API has read them all. The slot is free and the API healthy afterwards.
  - **No hello:** the link holds the slot only until the hello time (a second bridge gets 409 meanwhile), then is
    closed as a policy violation and audited.
  - **No ping answers:** the bridge is dropped and the slot freed.
  - **Slow headers** (a byte a second) are cut off by the 15 s header limit.
  - **Startup refuses** a plain `http://` bridge endpoint beyond this computer (`0.0.0.0`, `[::]`, another address)
    before binding anything.
  - **The real `MeshCore.Bridge` process** sends nothing to an API whose certificate isn't the pinned one: the API's
    audit log has no trace of the attempt, and the bridge names the API's thumbprint. With the right pin it links.
- **No product code changed**: every attack was already handled.
- **Runs in CI** on Windows (`test`) and Linux (`security-linux`).
- All 607 tests pass.

**B-08** (`9d2f470`):
- **`start-platform.ps1 -Bridge` / `start-platform.sh --bridge`** also start `MeshCore.Bridge` (layout D):
  - The API takes the radio from the bridge on `127.0.0.1:5083`; the bridge holds the radio, or the simulator.
  - It works from a release folder (`bridge/`) and from source.
  - The bridge password is made by the API and piped to the bridge, like the website password.
    `-NewBridgePassword` / `--new-bridge-password` makes a new one.
  - The script waits for the bridge to link before it starts the website.
- **`-ThisComputerOnly` / `--this-computer-only`** keeps the website on `127.0.0.1` over plain HTTP.
- **Fixed along the way:** Windows PowerShell 5.1 put a byte order mark in front of a piped password, so the bridge
  password was wrong (401, then the 5-minute lockout).
  - The scripts now pipe without one, and both `api-password` commands ignore a leading byte order mark.
  - A stored password with invisible characters is reported unusable, so the script makes it again.
  - 3 new tests.
- **Checked by hand,** both scripts in a scratch release folder, loopback only:
  - Layout D started with one command: bridge linked, radio `Connected`.
  - First-user setup and the sign-in page worked.
  - The device page showed the bridge.
  - A channel message sent through the bridge was `Sent`, and simulator messages arrived.
- All 610 tests pass.

**B-09** (`ba254e8`):
- **Releases** have `bridge/MeshCore.Bridge`, smoke-tested with `--self-check`. The `.deb` and the `.tar.gz` install a
  `meshcore-bridge` systemd unit, off until it is set up.
- **The bridge as a service:**
  - It runs as a Windows service or under systemd, and writes daily log files in its data folder (`logs/`).
  - It finds its settings the way the API does: the current folder when that has an `appsettings.json` (a Linux
    service runs in `/etc/meshcore-computer-client/bridge`), otherwise the program's folder.
- **Setting it up** (the API's computer first, then the bridge's):
  - **Windows:** `install-windows-service.ps1 -BridgeAddress <ip>` turns on the HTTPS bridge endpoint (5083, firewall
    open for that address only) and takes the radio through the bridge. It shows the bridge password and the API's
    thumbprint once. `-Only bridge -ApiUrl wss://… -ApiThumbprint … -Radio …` then installs `meshcore-bridge` under its
    own `NT SERVICE` account.
  - **Linux:** `configure-services.sh bridge-password` on the API's computer. On the bridge's,
    `configure-services.sh bridge-api-password --api-url … --thumbprint … [--check]`, which turns `meshcore-bridge` on.
  - **macOS:** `install-macos-service.sh --remote-bridge` on the API's Mac. `--only bridge` adds a `meshcore-bridge`
    LaunchAgent on the bridge's.
- **To support this:**
  - `MeshCore.Api bridge-password --endpoint <url>` turns the endpoint on (plain HTTP refused beyond loopback).
  - `MeshCore.Bridge api-password --api-url <url>` sets the API's address (plain `ws://` refused to another computer).
  - 5 new tests.
- **Install tests in CI**, layout B on one runner on Windows, Linux (`.deb`, x64 and ARM) and macOS:
  - The API's side shows the password and thumbprint, and the bridge's side takes them, with the simulator as its radio.
  - The bridge links over HTTPS with the API's certificate pinned, and the API has the radio through it.
  - The website works, and uninstalling removes all three services and the 5083 firewall rule.
- **Not tested by hand here:** the installers need admin or sudo (no UAC in this session). CI #90 ran them on all four
  platforms. The settings helpers were checked on copies of the real settings files.
- All 615 tests pass.

**B-10:** on hold (2026-12-13). The owner's running install holds the Heltec's only connection, and they'll test after
upgrading it. Agreed for when it runs:
- They free the radio themselves.
- The test database is kept for them, and only counts are reported.
- Nothing is sent over the radio.
- One computer: recovery is tested by stopping and restarting the bridge and the API.

**B-11** (`529d983`):
- **SETUP:** a "Radio bridge" section.
  - Layouts A–D, the ports, and how the link is protected (its own password, the pinned certificate, the firewall,
    the lockout, and the commands refused at the bridge).
  - Step by step on Windows, Linux and macOS, and by hand.
  - The bridge's settings, how to see that it works, and a problems table built from the programs' own messages.
- **PROTOCOL:** §6, the link.
  - The connection and the order of the API's checks.
  - Each message's code and layout, and the size and version rules.
  - Pings, frame times and the refused commands.
- **Elsewhere:** the install guides (where the bridge's files are) and the README. PLAN's phase table and its
  configuration section are up to date.
- Every anchor link in the changed pages was checked. The guides say the bridge comes in packages after v2.1.

**B-10, first run** (2026-12-13, after the owner upgraded to 2.2.0 and freed the radio). The 2.2.0 package in a
test folder (`C:\Tools\MeshCore-B10-test`, kept for the owner), on 127.0.0.1:25080–25083, with the bridge holding the
Heltec over WiFi:
- Linked and the radio connected within 2 s of starting the bridge. The API's handshake went through the bridge:
  "Heltec V4.3 OLED, firmware v1.18.0 on bridge 'B-10 test'".
- Live commands through the bridge: battery 147 ms, the radio's clock 18 ms. 76 contacts and 4 channels read. The
  Device endpoint showed the bridge linked, version 2.2.0, round trip 0.3 ms; the website ran on top.
- No messages or routes arrived in the first minutes. The owner then stopped the run to set the bridge up themselves,
  so incoming traffic and recovery (restarting the bridge and the API) weren't tested here.
- Found: run from inside `api\`, `MeshCore.Bridge api-password --stdin` and `MeshCore.Web api-password --stdin` wrote
  their passwords into the API's `appsettings.json` (a program uses the current folder's settings file). Run from the
  package's root it worked. SETUP now says to run from the root. Fixed after 2.2.0: a program uses the current folder's
  settings only if they're its own, by their top-level section (`MeshCore`, `Web`, `Bridge`; `SettingsLocation` in
  MeshCore.Settings), else its own folder's. 14 tests; the same pipe run from inside `api` then wrote each password to
  its own program's file.

**v2.2.1 released** (2026-12-13, release run #24, tag on `300603b`): all 7 packages with checksums, with the settings
fix and the updated guide. Left for B-10: incoming traffic and recovery, on the owner's own setup.
- SETUP gained: the bridge with your own radio on one computer (`-Bridge -Radio`), the by-hand steps for Windows with
  the firewall rule, and how to turn the bridge off again.

**v2.2.0 released** (2026-12-13, release run #23, tag on `25c601f`): all 7 packages with checksums, each with `bridge/`.
Next: B-10, once the owner has upgraded to 2.2.

## 8. Later: Kubernetes (Phase 13, its own plan, after the database work in Phase 12)

What the cluster step will need, so this step doesn't block it:
- **Container images** for the API and the website (Linux x64 and ARM64), with logs to stdout and `/healthz` probes.
- **One API replica** (StatefulSet). The single radio link means the API can't run twice.
- **The database in MySQL** (Phase 12, [DATABASE-PLAN.md](DATABASE-PLAN.md)), or SQLite on a volume for a small
  install. A persistent volume is still needed for the users and the Data Protection keys, unless Phase 12 moves them
  into the database.
- **Secrets from Kubernetes:** Linux has no DPAPI, so the website and bridge passwords come from a Kubernetes Secret
  (an environment variable or a mounted file) instead of `enc:v1:` in the settings.
- **Ingress with a real certificate** (for example Let's Encrypt) for the website and the bridge link. A certificate
  renewed every 90 days changes its thumbprint, so the bridge also needs "trust the system's CAs, check the host name"
  as an alternative to pinning.
- **Picking up a session after a short network drop:** sequence numbers on frames, and the bridge keeps the radio open
  and buffers for about 30 seconds. Then a blip on the internet path doesn't restart the radio session.
- The scripts' endpoint (5081) is off in the cluster.

## 9. Decisions (agreed with the owner, 2026-12-12)

1. **Names:** the API keeps the name `MeshCore.Api`, and the new program is `MeshCore.Bridge`, "the radio bridge".
   The guides call the three parts *radio bridge*, *API* and *website*.
2. **Direction:** the bridge dials out to the API (WebSocket over HTTPS). Nothing listens at the radio's site.
3. **Default:** layout A, the API straight to the radio, stays the default for one computer. The bridge is optional.
4. **Dangerous commands are refused by the bridge by default:** factory reset (`CMD_FACTORY_RESET` 51), private key
   export (23) and import (24). It's a guard at the radio's site in case the API is ever compromised.
   - The bridge never sends such a frame to the radio. It answers with a `refused` link message naming the command,
     which the API's `RemoteTransport` turns into a clear error for that command, so it can't be mistaken for a radio
     error. The bridge logs it with the command name, never the frame's contents.
   - The website then says this is turned off at the radio bridge, and how to allow it.
   - To allow them: `Bridge:AllowCommands` in the bridge's own settings, e.g. `[ "FactoryReset", "ExportPrivateKey",
     "ImportPrivateKey" ]`, then restart the bridge. The API can't change this setting.
   - Layout A (the API straight to the radio) is unchanged: the Admin-only rules in the API apply as today.
