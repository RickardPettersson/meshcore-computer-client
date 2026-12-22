# Tasks: split into `MeshCore.Api` and `MeshCore.Web` (Phase 9)

The design and the reasons behind it are in [SPLIT-PLAN.md](SPLIT-PLAN.md). This is the working list.

**How to use this list**

- Do the tasks in order within a phase. Tasks marked *(parallel)* can be done at the same time as the one before them.
- When you start a task, change its status to `🔄 in progress` with your name. When it's done, change it to `✅ done`
  with the commit hash. Use `⛔ blocked` (with a reason) if you're stuck.
- Each task should be one commit, or a few, with all tests green (`dotnet test MeshCore.slnx`).
- A task is done only when everything under **Done when** is true.
- Keep the status page (since removed) in step: its Phase 9 bar counts the ✅ tasks here.

| Status | Count |
|---|---|
| ✅ done | 22 (Phase 9 complete) |
| 🔄 in progress | 0 |
| ⬜ to do | 0 |
| — removed | 2 |

---

## Phase 9A: Prepare (still one app, no behaviour change)

### S-01 ✅ Extract `MeshCore.Contracts` (`ab4413b`)
Move the request/response records and enums out of the host into a new class library with no ASP.NET dependency.
- Move `Api/Contracts.cs` and `Api/AdvancedContracts.cs`, plus the claim, role, policy and hub event name constants
  (`MeshClaims`, `UserRole`, `AuthPolicies` names, `MeshHub.*Event`).
- Keep the existing namespaces at first, so the diff is only file moves and project references.
- Any `From(...)` mapping methods that use `MeshCore.Data` or radio types stay in the API, as extension methods.

**Done when:** `MeshCore.Contracts.csproj` builds with only `Microsoft.NET.Sdk`, the host references it, and all tests pass.

**Result:**
- Moved: all request/response records (including the battery and image ones), `CredentialRules`, `UserRole`,
  `RadioState`, `MeshClaims`, `AuthPolicies`, the hub names (`MeshHubNames`), and `MessageKind` / `MessageDirection` /
  `DeliveryStatus`.
- `MeshCore.Data` now takes the message enums from Contracts.
- Contracts references only `MeshCore.Protocol`, the pure protocol library, for `AdvertType` and `TextType`.
- The `From(...)` mappings are C# 14 static extension members in `MeshCore.Host/Api/ContractMappings.cs`, so no caller changed.
- All 279 tests pass.

### S-02 ✅ Extract `MeshCore.Hosting` (`a44ecbd`)
Move the shared hosting helpers into a class library (`Microsoft.NET.Sdk` with a `FrameworkReference` to ASP.NET Core).
- What moves: `HostingSetup` (Serilog log files, Windows service, systemd, app-folder paths), `AppVersion`,
  `SelfCheck`, and the certificate code in `HttpsCertificates` (CA and certificate issuing).
- Split `HttpsCertificates` so the "make a CA / issue a certificate" part can be reused for the internal CA (S-11).

**Done when:** the host uses the library, the release self-check (`--self-check`) still passes, and all tests pass.

**Result:**
- Moved: `HostingSetup` (service support, log files, website HTTPS setup), `AppVersion` and `HttpsCertificates`.
- New `CertificateIssuer`:
  - creates an authority, and issues server or client certificates (RSA, or ECDSA P-256 for the internal link);
  - saves and loads them with a Data Protection-protected password;
  - `HttpsCertificates` uses it, with the same subjects, lifetimes and files as before.
- **`SelfCheck` stays with the host** and will move to `MeshCore.Api` in S-05. It checks SQLite and SkiaSharp, which only the
  API uses. The website gets its own small self-check in S-06.
- 3 new tests (`CertificateIssuerTests`), and all 282 pass.
- A published single-file build with `-p:Version=9.8.7` passes `--self-check` and reports that version.

### S-03 ✅ Website uses only the API: architecture test (`fa96dc5`)
Add a test (NetArchTest, or plain reflection) that fails if any type in `MeshCore.Host.Web` uses
`MeshRadio`, `MeshStore`, `MeshDbContext`, `UserService`, `JwtKeyProvider` or anything in `MeshCore.Client` / `MeshCore.Data`.
Fix what it finds. Known cases:
- `SetupGate` and the certificate pages (`AccountController.Certificate*` use `HttpsState`, which is fine once it lives
  in `MeshCore.Hosting`).
- `TokenClaims` (decodes the JWT's claims for the cookie): move it to Contracts. It reads claims only and needs no key.

**Done when:** the test is in CI and passes.

**Result:**
- `tests/MeshCore.Host.Tests/WebArchitectureTests.cs` (in `tests/MeshCore.Web.Tests` since S-08) reads the compiled website code with Mono.Cecil, method bodies included:
  - `MeshCore.Host.Web*` controllers, filters and view models;
  - the compiled Razor views.
- It fails on any use of:
  - `MeshCore.Client`, `MeshCore.Data`, EF Core, SQLite or SkiaSharp;
  - any host type outside the website.
- Types are judged by their assembly, so the enums that kept the `MeshCore.Data` namespace but live in Contracts are allowed.
- A second test proves the scan really sees method bodies.
- **Found and fixed** (both moved to Contracts, namespaces kept):
  - `ConversationKey` (chat ids, used by the Messages controller);
  - `ImageExpiry` / `ImageExpiries` (the photo expiry picker in the chat view).
  - Grep had missed both.
- **Not moved, after all:**
  - `TokenClaims` reads only claim names from Contracts, so it stays in the website (it needs the JWT library, which the
    website keeps).
  - `SetupGate` already goes through the API.
- When the website becomes its own project (S-06), point the test at `MeshCore.Web` instead. Project references enforce the
  rest from then on.
- All 284 tests pass.

### S-04 ✅ Client IP and rate limits without the loopback exemption (`b7b6021`)
Today the sign-in rate limit skips loopback callers, because the website calls the API over loopback (`AuthSetup.cs`).
That is unsafe once the website can be on another machine.
- The website sends `X-MeshCore-Client-IP` on API calls.
- For now the API trusts it only from loopback. S-14 changes that to "only from a paired website certificate".
- The API rate-limits and logs by that IP.

**Done when:** tests show that two browsers with different IPs get separate sign-in limits through the website, and that
a direct API caller can't pick its own IP with the header.

**Result:**
- **Website:** `ClientIpHandler` (in `Web/MeshApiClient.cs`) adds `X-MeshCore-Client-IP` with the browser's address to
  every API call. It always replaces any value the browser sent.
- **API:** `Auth/ClientAddress.cs` believes the header only from loopback, and only as a single valid IP. Otherwise it
  uses the caller's own address. IPv4-mapped IPv6 addresses are normalised.
- **Sign-in limit:** 10 a minute, keyed by that address. The loopback exemption is gone.
  - The website pages and the API have separate buckets, so one sign-in isn't counted twice while both run in one process.
  - Local scripts are now limited too; the README says so.
- **Log:** signed-in and failed sign-in lines now say `from <address>`, the browser's when the call came through the website.
- **Tests:** `ClientAddressTests`, 11 cases, and all 295 tests pass.
  - The case "one browser using up its attempts doesn't lock out another" was checked to fail when the website stops
    forwarding the address.
  - Test browsers can now have their own IP, and the test website reaches the API from loopback, as in real use.
- **Note:** a script on the API's own computer can still set the header. That is the same computer, and S-14 tightens it to
  the paired website certificate.

---

## Phase 9B: Split into two apps

### S-05 ✅ Create `MeshCore.Api` (`9aaf75c`)
New `Microsoft.NET.Sdk.Web` project with controllers only (no views, no `wwwroot`).
- Move `Api/`, `Auth/`, `Radio/`, `Images/`, `Realtime/` (the API hub on `/api/v1/hub`) and `/healthz`.
- Its own `Program.cs` and `appsettings.json` with the endpoints `Local` (`127.0.0.1:5081`) and `Internal`
  (`127.0.0.1:5082`). Both are plain HTTP for now; S-12 secures `Internal`.
- Keep the first-run setup endpoints, OpenAPI and Scalar (Development only, as today).

**Done when:** `dotnet run --project src/MeshCore.Api -- --MeshCore:Connection=simulator` serves `/api/v1/device`, and the
existing API tests pass against it.

**Result:**
- **New project `src/MeshCore.Api`** (`MeshCore.Api.exe`): `Api/`, `Auth/`, `Radio/`, `Images/`, `Realtime/` and `SelfCheck`
  moved there unchanged (git sees them as renames). Namespaces stay `MeshCore.Host.*` until S-09, so the move stays a pure
  move.
- **`ApiServer`** (`Api/ApiServer.cs`) holds the whole API setup: storage, radio, battery log, console chat, auth, REST,
  images, the hub on `/api/v1/hub`, the API docs (Development or `Api:EnableDocs`) and `/healthz`.
- **`ApiProgram`** is the API's entry point. It listens on `Local` (`127.0.0.1:5081`) and `Internal` (`127.0.0.1:5082`),
  both plain HTTP until S-12. Any address outside `/api`, `/healthz`, `/openapi` and `/scalar` gets a 404 problem, not a
  redirect to a sign-in page it doesn't have.
- **`--self-check`** names the program it runs in (`MeshCore.Api` or `MeshCore.Host`).
- **`MeshCore.Host` stays the combined app** until S-09: it runs `ApiServer` next to the website, with the same ports and
  behaviour as 1.x.
  - It references the `MeshCore.Api` program, which needs two temporary settings in its project file: the self-contained
    check is off, and the API's own settings, runtime config and launcher are left out of its publish output.
  - The win-x64 and linux-x64 single-file builds have the same files as before, and `--self-check` passes.
- **Checked by hand:** `dotnet run --project src/MeshCore.Api -- --MeshCore:Connection=simulator` serves `/healthz`,
  401 without a token, `/api/v1/device` on both endpoints after first-run setup, and Scalar in Development.
- **Tests:** `ApiFactory` now hosts `MeshCore.Api` alone, so all API, auth, radio, image and hub tests run against it.
  `SiteFactory` hosts the combined app for the page tests.
  - The architecture test now also forbids the website from using the `MeshCore.Api` assembly. It was checked to fail when
    a website class uses `MeshRadio`.
  - 4 new tests (`ApiProgramTests`), and all 299 pass.
### S-06 ✅ Create `MeshCore.Web` (`5be5275`)
New `Microsoft.NET.Sdk.Web` MVC project, with its own `--self-check` for the release smoke test.
- Move `Web/`, `Views/`, `wwwroot/`, `libman.json`, the LAN HTTPS setup (5080/5443, `/Account/Certificate`), the
  security headers and the cookie and antiforgery setup.
- The cookie scheme then leaves the API's `AuthSetup`; the API accepts only bearer tokens.
- `Web:ApiBaseUrl` points to the API's internal endpoint (default `http://127.0.0.1:5082` until S-12).
- References only `MeshCore.Contracts` and `MeshCore.Hosting`.

**Done when:** with the API from S-05 running, every page works in the simulator at phone and desktop size, and the
architecture test from S-03 runs against this project.

**Result:**
- **New project `src/MeshCore.Web`** (`MeshCore.Web.exe`): `Web/`, `Views/`, `wwwroot/` and `libman.json` moved there
  unchanged. It references only `MeshCore.Contracts` and `MeshCore.Hosting`, so the compiler now enforces what the S-03
  test checked.
- **`WebProgram`** is the website's entry point: LAN HTTP 5080 and HTTPS 5443 with its own certificate, the security
  headers, the setup gate, and `/api` answered with "The REST API isn't on this port". `Web:ApiBaseUrl` defaults to the
  API's internal endpoint, `http://127.0.0.1:5082`. Its data folder (`Web:DataDirectory`, default `data`) holds only its
  keys, HTTPS certificates and logs.
- **Sign-in is split:**
  - The API accepts only bearer tokens; its cookie scheme and the bearer-or-cookie switch are gone.
  - The website has its own cookie (`AddMeshCoreWebAuth`) and its own sign-in limit per browser.
  - The policies come from one place, `AuthorizationSetup` in `MeshCore.Hosting`, which now references Contracts.
- **`--self-check`** for the release smoke test: it issues an RSA site certificate and an ECDSA client certificate, and
  counts the compiled views (37).
- **Found by the split:** the image upload limit was a constant of the API's `ImageUploadOptions`. Constants are copied
  into the code that uses them, so the S-03 scan couldn't see it. It is now `ImageLimits.MaxRequestBytes` in Contracts.
- **`MeshCore.Host` stays the combined app** until S-09. It runs both programs' setups in one process, with the
  bearer-or-cookie switch in its own `Program.cs`. `StaticWebAssetBasePath=/` serves the website's files at the root
  there. The win-x64 and linux-x64 builds have the same files as before (69 in `wwwroot`), and `--self-check` passes.
- **Checked by hand:**
  - Setup: `MeshCore.Api` with the simulator and `MeshCore.Web` side by side, as two programs.
  - All 26 pages load: the dashboard, chats, every contact and channel, the map, device, battery, settings, users and the
    certificate help.
  - Sending a chat message works. Phone and desktop layouts are fine, and HTTPS and the redirect work.
  - **Not yet:** live updates. The browser's `/hubs/mesh` gives 404 until S-07 adds it to the website, so pages show
    "not live" and update on reload.
- **Tests:** `WebOnlyFactory` hosts `MeshCore.Web` alone against `MeshCore.Api` alone. 3 new tests (`WebProgramTests`)
  cover setup, sign-in and pages, `/api` not served, and the sign-in limit. The architecture test now scans the whole
  `MeshCore.Web` assembly. All 302 pass.

Try it from source, in two consoles. The full guide comes to RUN-LOCAL.md in S-10. A 1.x install already uses 5080, 5081 and 5443, so stop it first or pass other ports.

```powershell
dotnet run --project src/MeshCore.Api -- --MeshCore:Connection=simulator
```

```powershell
dotnet run --project src/MeshCore.Web
```

### S-07 ✅ Live updates through the website (`bf10c82`)
- `MeshCore.Web` hosts `/hubs/mesh` for browsers (cookie auth, as today).
- A hosted service, `ApiHubRelay`, keeps one SignalR client connection to the API hub and forwards `message`, `radio`,
  `contacts` and `channels` events to the browser hub.
- It reconnects with backoff, and after a reconnect it tells browsers to catch up. `chat.js` already catches up on reconnect.
- Until S-14 the relay signs in with a dedicated service account. After S-14 it uses its certificate.

**Done when:** a message received by the simulator appears live in two browsers, and restarting the API shows
"reconnecting", then live updates resume without a page reload.

**Result:**
- **`LiveHub`** (`Web/LiveUpdates.cs`) is the browsers' `/hubs/mesh` in `MeshCore.Web`, with cookie sign-in and the `User`
  policy. A browser that connects is told at once whether live updates are flowing (the new `relay` event,
  `{ live: true|false }`).
- **`ApiHubRelay`** keeps one SignalR connection to the API's `/api/v1/hub` and forwards `message`, `radio`, `contacts`
  and `channels` unchanged.
  - When the API goes away it tells the browsers (`live: false`) and retries after 1, 2, 5, 10, then every 30 seconds.
  - When it's back it sends `live: true`, and the pages catch up (chat, chat list, unread count).
  - It signs in again when its token expires or is refused, for example after a password change or a new API install.
- **Pages:** a "Live updates are paused" notice appears while updates aren't flowing, and the chat's "live" mark hides.
  The combined `MeshCore.Host` never sends `relay`, so nothing changes there.
- **The relay's account (until S-14):** `Web:Relay:Username` and `Web:Relay:Password`. Without them the website works,
  logs a warning, and pages show live updates as paused. To set it up:
  1. In the website, Settings → Users → Add user: for example `web-relay`, role **User**, not Admin.
  2. Sign in once as that user and set its own password; the relay can't use an account with a pending change.
  3. Give the website the account, for example as environment variables `Web__Relay__Username` and
     `Web__Relay__Password`, and restart it.
- **Checked by hand:** `MeshCore.Api` with the simulator and `MeshCore.Web` with a relay account, as two programs, over
  real sockets (WebSockets).
  - A message sent in one tab appeared live in another, and a simulator message arrived live.
  - Stopping the API showed the paused notice; the relay logged the refused connections and retried.
  - Starting the API again reconnected within 10 seconds. The notice went away without a reload, and the next message
    arrived live.
- **Tests:** `LiveRelayTests`, 4 cases: events reach a browser through the relay; an API restart pauses, then resumes on
  the same browser connection; no relay account means paused; the browser hub needs a signed-in user. The first three
  were checked to fail when forwarding or sign-in is broken. All 306 pass.
### S-08 ✅ Split the tests (`52ded62`)
- Create `MeshCore.Api.Tests` (the API, auth and radio tests from `MeshCore.Host.Tests`).
- Create `MeshCore.Web.Tests` (the page tests). These host the API with `WebApplicationFactory<ApiProgram>` and point the
  website's `HttpClient` at its in-memory handler, so page tests still exercise the real API.
- Add one end-to-end test over real Kestrel sockets, for the relay.

**Done when:** all tests from 1.x pass in their new homes (count them: 279 at v1.4.0) and CI runs the new projects.

**Result:**
- `MeshCore.Host.Tests` is gone. Its 172 tests moved, none dropped or duplicated:
  - **`MeshCore.Api.Tests`, 96 tests:** REST API, sign-in and rate limits, radio, store, battery log, images and the API's
    hub. References only `MeshCore.Api`.
  - **`MeshCore.Web.Tests`, 76 tests:** pages, the relay, the website's own code (charts, links, view models), the
    architecture test and HTTPS certificates. References `MeshCore.Web`, plus `MeshCore.Api` only to run it in tests.
- **Page tests run the two programs separately.** `SiteFactory` now starts `MeshCore.Api` (`ApiFactory`) and
  `MeshCore.Web` (`WebOnlyFactory`) in memory. The website's API client and relay go to the API's in-memory handler from
  loopback, so every page test exercises the real API.
  - Five files mixed page and API tests, so they were split by test method. The page halves are `*PageTests.cs` and
    `BatteryWebTests.cs`.
  - One test changed, because it described the combined app. "The website cookie does not open the API" now checks that
    the website answers 404 for `/api` and that the API refuses the website's cookie with 401.
- **New `EndToEndTests`:** both programs on free loopback ports with real Kestrel sockets (`UseKestrel`, new in .NET 10).
  A browser signs in with the website's form and opens `/hubs/mesh` over a WebSocket only. A radio message then reaches
  it through the relay. With a wrong relay password the test fails, as it should.
- **Counts:** Protocol 91, Client 43, Api 96, Web 77, total 307. That is the 279 from v1.4.0, plus the tests added in
  S-03 to S-08. CI needed no change: `build/test.ps1` runs the whole solution, which lists the new projects.
- **Not covered:** the combined `MeshCore.Host` no longer has tests of its own wiring (for example the cookie-or-bearer
  scheme). CI still builds it, and S-09 deletes it.

### S-09 ✅ Remove `MeshCore.Host` (`a69b27b`)
Delete the project and update `MeshCore.slnx`, `build/package.ps1`, `build/test.ps1`, `build/take-screenshots.cs` and
both workflows so they build the two apps.
- Rename the namespaces `MeshCore.Host.*` to `MeshCore.Api.*` and `MeshCore.Web.*`, including the tests' `MeshCore.Host.Tests`
  (kept through S-08 so the split was file moves only).

**Done when:** a clean clone builds and tests with `dotnet test MeshCore.slnx`, and nothing refers to `MeshCore.Host`.

**Result:**
- **`src/MeshCore.Host` is deleted,** with its publish profiles. The app is now `MeshCore.Api` and `MeshCore.Web`.
- **Namespaces:**
  - Contracts: `MeshCore.Contracts`, one namespace. Its enums keep `MeshCore.Data`, as before.
  - Hosting: `MeshCore.Hosting`.
  - API: `MeshCore.Api.*`. The `Api/` folder became `Endpoints/`, to avoid `MeshCore.Api.Api`.
  - Website: `MeshCore.Web` and `MeshCore.Web.Controllers`.
  - Tests: `MeshCore.Api.Tests` and `MeshCore.Web.Tests`.
  - Each program and test project has `using MeshCore.Contracts` project-wide.
- **Removed, because they only mattered with both in one program:**
  - `Web:SeparatePorts`;
  - the website's fallback to the API's old `Kestrel:Endpoints:Api` address (`Web:ApiBaseUrl` or `127.0.0.1:5082` now);
  - `StaticWebAssetBasePath` (wwwroot is still served at the root, checked from source and from the package);
  - the `MeshCore.Host` InternalsVisibleTo entries.
- **`build/package.ps1`** publishes both programs, single-file and self-contained, into `api/` and `web/` folders,
  plus `meshcore-cli` at the top.
  - Smoke test: `--self-check` for both, then the API with the simulator until `/healthz` says Connected, then the
    website until it shows its setup page (which it gets from the API).
  - Until S-20 (done) there were no service scripts in the package and no `.deb`. Those were built for one service, and S-20
    rebuilds them for two. The 1.x versions stay in `tools/` until then.
  - `release.yml` builds five packages instead of seven. S-19 finishes the 2.0 packaging and the release notes.
- **`build/take-screenshots.cs`:** its start steps use the two programs. `build/test.ps1` and `ci.yml` needed no change.
- **Checked:**
  - Windows package: built and smoke-tested, 130 MB zip, 69 wwwroot files as before.
  - Linux x64 package: built; both programs and the CLI are executable in the `.tar.gz`.
  - A clean clone passes `dotnet test MeshCore.slnx`: 307 tests.
- **Still naming `MeshCore.Host`, on purpose:**
  - the 1.x install guides (`docs/install-*.md`, rewritten in S-23);
  - the 1.x service scripts (`tools/service/`, `tools/deb/`, replaced in S-20);
  - this plan's history.

### S-10 ✅ Run the whole platform as two console apps *(parallel)* (`8c971e6`)
Both apps must stay easy to run as plain **Windows console applications** on one computer; services are optional.
- Both run in a console with a readable log. Ctrl+C stops them cleanly.
  - The API keeps the console chat, and it is the only app with the TCP connection to the companion.
  - The website starts even when the API is down. It shows "API unreachable", then connects when the API comes up.
- `start-platform.ps1`, in the repository root and in the release zip:
  - starts the API, waits for `/healthz`, pairs on first run (once S-13 is done), starts the website and opens the browser;
  - options `-Simulator`, `-Radio <address>` and `-SameWindow`;
  - works with the release's `.exe` files and with `dotnet run` from source.
- Launch profiles for both apps, so Visual Studio can start both (multiple startup projects).
- [RUN-LOCAL.md](RUN-LOCAL.md) matches what was built. The README's "Run (development)" and "Try it without a radio"
  sections point to it.

**Done when:** on a clean Windows computer, both from the release zip with no .NET installed and from source with the
.NET 10 SDK, `.\start-platform.ps1` brings up a working site connected to the radio by following RUN-LOCAL.md alone.

**Result:**
- **The website runs while the API is down.**
  - The API client raises `ApiUnreachableException` when it gets no answer at all (connection refused or timeout).
    It is kept apart from `ApiException` (the API answered and refused), so no page mistakes it for "radio offline".
  - A middleware shows an "API unreachable" page (503, `Retry-After: 5`, refreshes every 5 seconds), or a JSON problem
    for the pages' own scripts. It logs at most every 30 seconds.
  - The radio and unread badges in the layout just hide.
  - The page carries on by itself once the API answers: checked in a browser, and by a test that brings the API up
    under a running website.
- **`start-platform.ps1`** in the repository root and in the Windows package:
  - finds the release (`api\`, `web\`) or the source tree, and from source builds both first;
  - checks that the four ports are free, and names them if not, for example when 1.x still runs;
  - starts the API, waits for `/healthz` and shows the radio's state, then starts the website, waits for it, and
    opens the browser;
  - by default gives each program its own titled window that stays open when the program stops, so an error stays
    readable;
  - options `-Simulator` (data kept apart in `data-sim`), `-Radio`, `-SameWindow` (one Ctrl+C stops both; console
    chat off), `-NoBrowser` and `-PortOffset` (to run next to 1.x).
  - Pairing (S-13) goes where the script says so.
- **Ctrl+C:** a real Ctrl+C sent to each window (and to the shared window with `-SameWindow`) stopped the programs
  cleanly within a second; their logs end with "Application is shutting down".
- **Launch profiles:** "MeshCore.Api (simulator)" next to the existing ones, and the website opens the browser.
  `MeshCore.slnLaunch` has two Visual Studio multi-project profiles, "Platform (API + website)" and "Platform with the
  simulator". Visual Studio itself wasn't tried here.
- **Found and fixed:** the Web SDK published every `.json` under a project folder, so a local `data-sim` folder (with
  `appsettings.auth.json`) ended up in the package. The package script's guard refused to package it. Both projects
  now leave `data/` and `data-*/` out of the build entirely (`DefaultItemExcludes`).
- **The package** also carries `docs\RUN-LOCAL.md`.
- **[RUN-LOCAL.md](RUN-LOCAL.md)** describes what was built: the radio setting, the quick start, options, starting by
  hand, Visual Studio, the relay account (until S-14), settings and troubleshooting. The README's run sections point to it.
  - Left out of the older target text: the first-run prompt that would write the radio address into `appsettings.json`
    (from source that edits a tracked file; `-Radio` or the settings file instead), and `[api]`/`[web]` prefixes with
    `-SameWindow` (each log line already names its source).
- **Checked:**
  - From source: both modes, simulator, spare ports.
  - From the unpacked Windows release zip, with `dotnet` removed from PATH: the simulator connected, the setup page
    came up over HTTPS, and Ctrl+C stopped both programs.
  - Not done here: a truly clean computer, or a real radio, because the owner's 1.x holds the radio and the default
    ports.
  - Tests: 308 pass (one new).

---

## Phase 9C: Secure the link between the apps

> **Changed 2026-12-11:** this phase was planned as mutual TLS with a private certificate authority. At the owner's
> request the link uses HTTP Basic with a generated **website password**, stored encrypted in both `appsettings.json`
> files (design: [SPLIT-PLAN.md §4](SPLIT-PLAN.md#4-security-design-for-the-internal-link), setup:
> [WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md)). The tasks below replace the old S-11 to S-18. S-17 and S-18 are
> removed, so the numbers in Phase 9D stay as they were.

### S-11 ✅ Encrypted settings values (`0616efb`)
In `MeshCore.Hosting`, used by both programs:
- `SettingsProtector`: encrypts a value to `enc:v1:<Data Protection payload>` (purpose `MeshCore.Settings.v1`, the
  program's own key ring) and decrypts it.
- A configuration step that decrypts `enc:v1:` values for the settings that hold secrets, after all sources are loaded
  (so environment variables and the command line can use them too). A value that can't be decrypted stops startup
  with a clear message naming the setting and the fix (make a new password), never the value.
- **Encrypt on start:** a plain value in one of those settings is encrypted and written back to the file it came from,
  and the log says so. If the file can't be written: a warning, and the plain value is used.
- `JsonSettingsFile`: sets one key in a settings file and keeps the rest of the file as it was (order, other keys).
  Writes to a temporary file first, then replaces, so a crash never leaves half a file.
- Both programs load an optional `appsettings.Local.json` after `appsettings.json`; `.gitignore` covers it.

**Done when:** tests show that a value encrypted by one key ring can't be read with another; that a plain value is
encrypted in the file on start and the rest of the file is unchanged; and that a broken value stops startup with a
message that contains no secret.

**Result:**
- `MeshCore.Hosting/EncryptedSettings.cs`:
  - `SettingsProtector` uses the same key folder and application name as the program's Data Protection, so it is the
    program's own key ring.
  - `JsonSettingsFile.SetString` splices the new value into the file's text (UTF-8 offsets from `Utf8JsonReader`), so
    comments, order, formatting, line endings and a byte order mark stay as they were. Missing sections are added in
    the file's own indentation. Writes go to `.tmp`, then replace the file.
  - `UseEncryptedSettings(dataDirectory, keys)` decrypts `enc:v1:` values, or encrypts a plain value in the file it came
    from (found through the configuration providers). Values from the command line or environment are used as they
    are, with a note. The plain values are added as the last configuration source, so they win even after the file
    reloads.
- **The programs:**
  - The API protects `Api:Website:Password` (from S-12).
  - The website protects `Web:Api:Password` (from S-13) and `Web:Https:CertificatePassword`. (Until S-13 it also
    protected `Web:Relay:Password`, which S-13 removed.)
  - A value that can't be decrypted stops the program with exit code 1 and a message naming the setting and the fix.
- **`appsettings.Local.json`** is loaded right after `appsettings.{Environment}.json`, before the environment and the
  command line. It is in `.gitignore`, left out of the build and publish (`DefaultItemExcludes`), and refused by the
  package script's leak guard.
- **Tried by hand:**
  - A website from source with a plain relay password in `appsettings.Local.json`: the first start logged
    `Encrypted Web:Relay:Password in appsettings.Local.json` and the relay connected to a simulator API. The second
    start read the `enc:v1:` value, connected again, and left the file alone.
  - The same file with another data folder (another key ring): exit code 1 and the "Can't decrypt" message, with
    neither the password nor the encrypted value in it.
- **Tests:** 322 pass, 14 of them new (`EncryptedSettingsTests`).

### S-12 ✅ The API checks the website password (`f2a91cc`)
- Command: `MeshCore.Api website-password` makes a 256-bit password (43 characters, base64url) and stores it
  encrypted in `Api:Website:Password`, in `appsettings.json` (from source: `appsettings.Local.json`). It prints the
  password once, with what to do next. `--quiet` prints only the password, for a pipe. `--file <path>` picks another
  settings file. Then it exits.
- A Basic authentication handler on the `Internal` endpoint only:
  - username `Api:Website:Username` (default `website`); passwords compared in constant time (SHA-256, then
    `FixedTimeEquals`);
  - success gives a `WebFrontend` principal; it may call the anonymous auth endpoints and subscribe to the hub, and
    nothing else without a user;
  - the user's JWT comes in `X-MeshCore-User`; a user endpoint needs both;
  - 401 with no `WWW-Authenticate` realm; 503 "website password not set up" when there is none; `/healthz` stays open;
  - 5 wrong passwords from one IP within a minute: 429 for that IP for 5 minutes.
- Token audiences: `meshcore-web` for tokens issued on `Internal`, `meshcore-local` for the `Local` endpoint; each
  endpoint refuses the other's tokens. The local endpoint refuses Basic.
- `X-MeshCore-Client-IP` is believed only with the right website password (replaces the loopback rule from S-04).
- `Authorization` and `X-MeshCore-User` are never logged.

**Done when:** tests show: no password or a wrong one gets 401 everywhere but `/healthz`; the password alone gets 401
on every user endpoint; a token issued through the website is refused on the local endpoint and a local token on
the internal one; the sixth wrong try gets 429; a spoofed client IP without the password is ignored.

**Result:**
- **Which port a request came in on:** each Kestrel connection is tagged with its endpoint (`Local` or `Internal`)
  through connection middleware on the named endpoints (`ApiEndpoint.TagKestrelEndpoints`). An untagged request counts
  as `Local`, the endpoint that trusts nothing but a bearer token. Tests tag their in-memory requests the same way
  (`ApiFactory.ArriveOn`, `WebsiteClient`).
- **`WebsiteAuthMiddleware`** (`MeshCore.Api/Auth/WebsiteAuth.cs`), before routing, authentication and rate limits:
  - on `Internal`, everything but `/healthz` needs the website password (Basic, constant-time compare);
  - with it, the request gets the website identity (role `WebFrontend`), and the user's token moves from
    `X-MeshCore-User` to where the bearer handler reads it;
  - on `Local`, the website password is refused ("Bearer token required").
- **401, not 403, for the website alone:** every user policy refuses `WebFrontend`. An authorization result handler
  turns that refusal into 401, so to the website it reads "this user isn't signed in", also for a user token that has
  expired. The hub uses a new `LiveUpdates` policy: a user, or the website itself.
- **Token audiences:** `meshcore-web` and `meshcore-local`. Each endpoint accepts only its own. Tokens issued before this
  change (audience `MeshCore.Api`) are refused, so **users and scripts sign in again once**.
- **Client IP:** `X-MeshCore-Client-IP` is believed only on a request the middleware marked as the website's.
- **Lockout:** `WebsiteLockout` blocks an address for 5 minutes after 5 wrong passwords within a minute (429 with
  `Retry-After`), even for the right password. `/healthz` stays open.
- **The `website-password` command:**
  - writes an `enc:v1:` value with the API's own key ring: to `appsettings.json` in a release, and to
    `appsettings.Local.json` from source (the Development environment);
  - `--quiet` prints only the password and `--file` picks another file;
  - a password set by hand shorter than 32 characters stops startup.
- **Transition until S-13:** while no website password is set, the internal endpoint works as before (callers on this
  computer, user token in `Authorization`) and the API logs a warning. The website doesn't send the password yet, so
  **setting one now cuts the website off** until S-13 (WEBSITE-PASSWORD.md says so).
- **Tried by hand** with the API from source on spare ports:
  - Real Kestrel tagged both ports. On 5082, `/healthz` gave 200; with no password or a wrong one, 401; with the
    right one, 200; with the password alone on `/device`, 401. On 5081: 200 with no auth, and 401 with the website
    password.
  - The sixth wrong password overall got 429 with `Retry-After: 300`, and the log said it blocked the address.
  - The password never appeared in the log.
  - In transition mode the unchanged website showed its setup page through the API.
- **Found for S-13:** `dotnet run` prints "Using launch settings from …" on standard output, so in a pipe from source the
  website must take the password from the last line of its input.
- **Tests:** 343 pass, 21 of them new or rewritten (`WebsitePasswordTests`, `ClientAddressTests`).

### S-13 ✅ The website sends the website password (`af65e9f`)
- Command: `MeshCore.Web api-password` asks for the password (input hidden), or reads it with `--stdin`, checks its
  format and stores it encrypted in `Web:Api:Password` (same file rules as S-12). `--check` then tries it against the
  API and says whether the API accepted it.
- `MeshApiClient` sends `Authorization: Basic` on every request, and the user's token in `X-MeshCore-User`.
- The SignalR relay (S-07) signs in with the website password. The relay account (`Web:Relay:Username`/`Password`)
  is removed, along with its "set up a relay user" documentation.
- Clear pages, like the "API unreachable" page from S-10: "The website password isn't set up" (with the command to
  run) and "The API refused the website password". Both are logged at most every 30 seconds.
- `--stdin` takes the last non-empty line of its input (from source, `dotnet run` prints a line of its own first).
- The API ends the S-12 transition: with no website password, every internal request but `/healthz` gets 503 "website
  password not set up".
- A 401 from the API means the user isn't signed in (any more): sign them out of the website (S-12 sends 401, not 403,
  when only the website was recognized).

**Done when:** with the same password on both sides every page and live updates work, with no relay account; with
none or a wrong one, the website shows the matching page, and recovers after the fix and a restart.

**Result:**
- **The website's side:**
  - `MeshCore.Web api-password` (in `Web/WebsitePassword.cs`): the hidden prompt, `--stdin` (last non-empty line),
    `--file`, `--check`. A value shorter than 32 characters or with spaces exits with 1; a refused `--check` with 2.
    It stores an `enc:v1:` value with the website's key ring, by the same file rules as S-12.
  - `WebsitePasswordHandler` is first in the `MeshApiClient` chain and in the relay's: Basic on every call, the user's
    token in `X-MeshCore-User`. With no password it doesn't call the API at all.
  - The relay sends the same `Authorization` header on its WebSocket. `Web:Relay:*` and its settings are gone.
- **The API's side:** the transition is over. With no website password every internal request but `/healthz` gets
  503. A refusal of the website itself carries `X-MeshCore-Website-Password` (`not-set-up`, `missing`, `wrong`,
  `blocked`), so the website can tell it from a user who isn't signed in (401 without the header, which signs the
  user out of the website as before).
- **Pages:** "The website password isn't set up" (says which side, with the one-line command) and "The API refused
  the website password", as HTML (503, refreshes itself) or as JSON for the pages' fetch calls. Logged at most every
  30 seconds.
- **Found and fixed while trying it:** a website with the wrong password, whose page refreshes itself, soon reached
  the API's limit of wrong passwords and got this computer blocked for 5 minutes, after the fix too. After a
  refusal the website now waits a minute (or the API's `Retry-After`) before asking again (`WebsiteRefusals`).
  Twenty page loads in ten seconds then cost the API one wrong password and no block.
- **Tests:** the in-memory API in the website's tests is now started once, before the website. Its relay and the test
  both built it at once, which made two API hosts on one data folder and failed about a quarter of the page tests.
- **Tried by hand** with both programs from source on spare ports and the simulator:
  - the one-line pipe from WEBSITE-PASSWORD.md set both `appsettings.Local.json` files to `enc:v1:` values and showed
    no password; the relay logged `connected`, and setup and the dashboard worked in the browser;
  - `api-password --stdin --check` with another password: "refused: it isn't the API's password", exit code 2; after a
    restart, the "refused" page;
  - the pipe again and a restart of both: the site and the relay worked again;
  - no log held a password, an `enc:v1:` value or a Basic header.
- **Not yet:** `start-platform.ps1` doesn't set the password up (S-14), so until then it brings up the "not set up"
  page unless the password was set by hand.
- **Tests:** 353 pass, 11 of them new (`WebsitePasswordPageTests`, `WebsitePasswordTests`); the relay and end-to-end
  tests run without a relay account.
### S-14 ✅ One-step setup, audit log and hardening (`fdf71c6`)
- `start-platform.ps1`, on first run (either side has no password): runs
  `MeshCore.Api website-password --quiet | MeshCore.Web api-password --stdin`. The password is never shown, never on
  a command line, never written unencrypted to disk. `-NewWebsitePassword` changes it on both sides.
- [WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md) is updated to what was built, packaged in `docs\`, and linked from
  RUN-LOCAL.md. RUN-LOCAL.md loses the relay account section.
- Audit log (its own Serilog file in the API's `logs`): refused passwords, blocked addresses, refused tokens, password
  changes. Never secrets.
- Hardening: Kestrel limits (body size, headers, request timeout) on the API; `no-store` on auth responses.

**Done when:** from a fresh release folder, `.\start-platform.ps1 -Simulator` brings up a working site with both
`appsettings.json` files holding `enc:v1:` values and no plain password anywhere on disk; `-NewWebsitePassword`
changes both and the site works after the restart.

**Result:**
- **`--status`** on both commands (`website-password`, `api-password`): exit code 0 when the program has a password it
  can use, 3 when it has none, 4 when it has one it can't use (another key ring, or too short). It prints nothing
  secret and changes no file (`PasswordSettingStatus` in Hosting).
- **`start-platform.ps1`** asks both, with the settings of this run, before starting anything. If either isn't 0, or
  with `-NewWebsitePassword`, it pipes `website-password --quiet` into `api-password --stdin` and asks again; if
  that still fails it stops with both answers. This also covers switching between `-Simulator` and a radio: the
  simulator's `data-sim` folder has its own keys, so the API can't read the other folder's value and gets a new one.
- **Audit log** (`AuditFile` in Hosting): `logs/audit-YYYYMMDD.log` in the data folder, 90 days, a shared file. Events
  of the logger category `MeshCore.Audit`: refused website passwords, blocked addresses, refused tokens (expired,
  invalid, revoked, other endpoint; never the token), sign-ins and failed sign-ins, first-run setup, user and
  password changes. The commands write "new website password" lines to it directly.
- **Found and fixed:** with Serilog's default every host logged through the process-wide static logger, so hosts in
  one process (the tests) wrote into each other's files. Each host now keeps its own (`preserveStaticLogger`).
- **Hardening** (`ApiHardening`): request bodies up to 1 MB (the photo upload keeps its 25 MB), headers at most 32 KB
  and 64 of them, 15 s to send them, a minimum upload rate, caps on connections and live-update connections.
  `Cache-Control: no-store` on `/api/v1/auth` and `/api/v1/users`. A request over a limit got 500 at first; the
  exception handler now answers with Kestrel's own status (413 "Request too large").
- **Found and fixed:** the package script's smoke test started both programs without a website password, so since
  S-13 it got the "not set up" page and failed (CI doesn't run it; the release workflow does). It now gives both a
  throwaway password through environment variables, so nothing is written into the staged settings. The package also
  has `docs/WEBSITE-PASSWORD.md`.
- **Tried by hand** from a fresh release folder (built with `build/package.ps1`, smoke test passed), with
  `-PortOffset 10000` next to the owner's 1.x:
  - `-Simulator`: set the password up, both `appsettings.json` files held `enc:v1:` values, no settings file held a
    plain one, live updates connected, the setup page loaded, and the audit log had the "new website password" line;
  - `-Simulator` again: no setup, the value unchanged; `-NewWebsitePassword`: a new value, the site worked;
  - `-Radio 192.0.2.1:5000` (another data folder): "can't decrypt", a new password for both, the site worked;
  - from source: the same, into the two `appsettings.Local.json` files. A 2 MB request to the API got 413 and
    `no-store` was there.
- **Tests:** 360 pass, 7 of them new (`HardeningTests`, and `--status` for the website).
### S-15 ✅ HTTPS for two computers, and safe endpoint binding (`8d9778d`)
- The API refuses to start if `Internal` binds to a non-loopback address over plain HTTP, or `Local` binds to anything
  but loopback (`Api:LocalEndpoint:Enabled`, default `true`, turns it off).
- With HTTPS on `Internal`: the API creates its own certificate for it (separate from the LAN HTTPS certificate;
  SANs from `Api:Internal:HostNames`), and `website-password` prints its SHA-256 thumbprint.
- The website pins `Web:Api:CertificateThumbprint` for an `https://` API address, and refuses any other certificate.
  Nothing turns off certificate validation, including in Development.
- The README REST API section describes the two endpoints.

**Done when:** two programs on different addresses work over HTTPS with the pinned thumbprint; a wrong thumbprint
fails with a clear message; a LAN bind over plain HTTP stops startup with a clear message.

**Result:**
- **Binding rules** (`EndpointBinding` in `MeshCore.Api/Hosting/InternalEndpoint.cs`), checked before anything starts:
  - every endpoint but `Internal` counts as the local one (untagged connections are treated as Local), so it must
    listen on `127.0.0.1`, `::1` or `localhost`. Wildcards (`*`, `+`, `0.0.0.0`, `::`) and names are refused;
  - `Internal` over `http://` must be on loopback; over `https://` it may listen anywhere;
  - `Api:LocalEndpoint:Enabled` = `false` leaves the local endpoint out of Kestrel's settings (a filtered copy, as
    configuration keys can't be removed) and out of the check.
- **The internal certificate** (`InternalCertificate`): ECDSA P-256, signed by a throwaway authority, ten years, in
  `data/internal-https/internal.pfx` with its password encrypted by the API's key ring (`HostingSetup.KeyRing`, now
  shared with the settings encryption). Its names are localhost, the loopback addresses, the computer's name, the
  endpoint's own host and `Api:Internal:HostNames`. It's remade only when missing, within 30 days of expiry, or when
  the names change. The API logs its thumbprint at start.
- **Found and fixed:** Kestrel fills in a default certificate before the endpoint's own setup runs, so at first the
  API served the .NET development certificate and the pin failed. The API's certificate now always wins, unless the
  endpoint's settings name a certificate themselves.
- **Commands:** `website-password` prints the thumbprint and the matching `api-password --thumbprint` line;
  `website-password --thumbprint` prints it alone (exit code 1 when the endpoint isn't HTTPS).
  `api-password --thumbprint <it>` stores `Web:Api:CertificateThumbprint` (normalized: no colons, upper case), and
  `--check` says when the certificate doesn't match.
- **The website** (`ApiCertificatePin`, `ApiCertificateHandler`): the API client's and the relay's handler accept only
  the pinned certificate, compared in constant time; the relay's WebSocket uses the same check. Without a pin the
  normal checks apply. A refused certificate gives the page "The API's certificate doesn't match" with both
  thumbprints, and the website sends nothing. It refuses to start with `http://` to another computer or a malformed
  thumbprint.
- **Tried by hand** with both programs from source:
  - the three refusals (API: website port on `0.0.0.0` over HTTP, scripts port on `0.0.0.0`; website: `http://` to a LAN
    address): exit code 1 with the messages;
  - the API's website port at `https://127.0.0.2:15082` (another address than the website's), set up with
    `website-password --thumbprint` and the pipe with `api-password --thumbprint`: the relay connected over HTTPS,
    pages worked, and curl without the pin was refused;
  - a wrong thumbprint: the page with both thumbprints, the relay saying why, `--check` naming the API's thumbprint,
    and no password reached the API.
  - Not tried: two physical computers on the LAN (binding a LAN address could raise a Windows Firewall prompt).
- **Tests:** 383 pass, 23 of them new (`EndpointBindingTests`, the website's link and thumbprint tests, and an
  end-to-end test over real sockets: the right pin works for pages and the relay's WebSocket; another pin, or none,
  gets the certificate page).
### S-16 ✅ Security test suite *(parallel with S-12 … S-15, finished last)* (`0bf52ef`)
`MeshCore.Security.Tests` runs both programs on real loopback sockets. It covers:
- no password, a wrong password, a wrong username, an empty password;
- the password alone on user endpoints;
- tokens replayed across endpoints (both ways);
- lockout after repeated wrong passwords, and that it ends;
- a spoofed `X-MeshCore-Client-IP`;
- encrypted settings: another key ring, a broken value, plain-value encryption on start;
- no secret in any log file after a full run (search the logs for the password and the tokens);
- HTTPS: a pinned thumbprint that doesn't match; a non-loopback plain HTTP bind and a non-loopback local endpoint
  (startup refuses).

**Done when:** all pass in CI on Windows and Linux.

**Result:**
- **`MeshCore.Security.Tests`** starts the real programs as their own processes (`dotnet MeshCore.Api.dll` and
  `dotnet MeshCore.Web.dll` from the test output folder), each in a folder of its own with its own `appsettings.json`
  and data folder, on loopback ports. Each attack comes from its own `127.0.0.x` address, so a block it causes never
  touches the website on `127.0.0.1`. Programs a failed test leaves running are stopped when the run ends.
- **Covered:**
  - the internal endpoint with no password, a wrong one, an empty one, a wrong username, a malformed header or the
    password as a bearer token: 401, and `/healthz` is all there is;
  - the website password alone on user endpoints (device, contacts, channels and a channel's secret, conversations,
    users, `auth/me`): 401;
  - tokens replayed across endpoints, both ways, in `Authorization`, in `X-MeshCore-User` and in the hub's query string;
  - an account locked by five wrong passwords, even for the right one, and unlocked when the lockout ends
    (`Auth:LockoutDuration` is 3 seconds in the test);
  - five wrong website passwords block that address (429, `Retry-After` five minutes) while the website carries on;
    that the block ends is one test with the API in the test process and its clock moved forward;
  - a forged `X-MeshCore-Client-IP`: the sign-in limit still applies, and only the real address is logged;
  - encrypted settings in both programs: a value from another key ring and a broken `enc:v1:` value stop startup
    (exit code 1, the value isn't shown), and a plain password is encrypted in the file on start;
  - unsafe addresses refused at startup (the scripts' port on `0.0.0.0` over HTTP or HTTPS, the website's port on
    `0.0.0.0`, `[::]` or a LAN address over HTTP, the website's `http://` to another computer), before anything is bound;
  - a pinned thumbprint that doesn't match: the certificate page, and no password reached the API; the right one works;
  - after a full run (a script, a user changing their password, live updates by token and through the website's relay,
    a browser signing in and out, wrong guesses of each kind), no password, token, part of a token, or cookie is in
    any log file or on either console.
- **Found and fixed:** with ASP.NET's own logging turned up to Information, as people do when troubleshooting, request
  addresses put a script's live-update token (`?access_token=`) in the log file. The shipped settings keep that logging
  at Warning, so it didn't happen by default. Now every log event is masked (`LogRedaction`: `access_token=***`), and
  the leak test runs with that logging at Information.
- **CI:** a new Linux job runs the security suite; `build/test.ps1` takes a test project's path.
- **Tests:** 413 pass on Windows, 30 of them new.

### S-17 — Removed
Was "Rotation, revocation and hardening" for certificates. Changing the password is in S-14, hardening in S-14 and S-15.

### S-18 — Removed
Was the certificate security test suite; replaced by S-16.

---

## Phase 9D: Ship v2.0.0

### S-19 ✅ Packaging and release workflow (`14923ab`)
- `build/package.ps1` puts both apps in one package per platform (`api/` and `web/` folders, single-file each), plus
  `start-platform.ps1` (and a `start-platform.sh` for Linux and macOS).
- `release.yml` smoke-tests both: `--self-check`, then start both with the simulator and load `/healthz` and
  the sign-in page through the website, after setting the website password on both sides.

**Done when:** a test tag (`v2.0.0-test.1`, only when asked) produces all packages and the smoke tests pass.

**Result:**
- The package layout (`api/` and `web/`, single-file each, plus meshcore-cli and the docs) was already there from S-09.
  New: **`start-platform.ps1` in every package**, and **`start-platform.sh`** for Linux and macOS, executable in the
  `.tar.gz` (and in git).
- **`start-platform.sh`** (bash 3.2 and newer, so macOS's own bash works): the same as the PowerShell script, in one
  terminal. Release folder or repository; checks the ports; sets the website password up through a pipe when either
  side has none it can use (`--new-website-password` for a new one); starts the API, waits for `/healthz`, then the
  website; Ctrl+C or SIGTERM stops both. Options `--simulator`, `--radio`, `--port-offset`, `--no-browser`. Documented
  in RUN-LOCAL.md.
- **The smoke test** (`build/package.ps1`, run by `release.yml` on each platform's own runner) works on a copy of the
  package, so the package never holds a password:
  - `--self-check` for both programs;
  - the website password set on both sides: on Windows with the `website-password --quiet | api-password --stdin`
    pipe, then `--status` for both; on Linux and macOS `start-platform.sh --simulator` does it and starts both, as a
    user runs it;
  - `/healthz` with the simulator connected, the setup page through the website, then (after a script makes the Admin
    on the API's own endpoint) the sign-in page;
  - the copy's settings hold the password encrypted (`enc:v1:`), the package's hold none.
  A local Windows run leaves the website's HTTPS off (it listens on the network and Windows Firewall would ask); on
  GitHub Actions it is on.
- `release.yml`: the header and the release notes describe the 2.0 package and its start scripts. The install guides
  (still 1.x) are for S-20 and S-23.
- **Tried by hand:**
  - `package.ps1 -Version 2.0.0-dev.1` on Windows: the smoke test passed; the zip has `start-platform.ps1` and no
    password, data or keys;
  - a `linux-x64` package built on Windows: `start-platform.sh` and the three programs are mode 755;
  - `start-platform.sh` in Git Bash, on a copy of the Windows package (small wrappers bound the website to 127.0.0.1):
    the first run set the password up and started both (setup page through the website), SIGTERM stopped both; the
    second run reused the password; a second copy while it ran was refused (ports in use).
- **Not yet run:** the Linux and macOS smoke tests on GitHub's runners. They run on a manual Release run or a tag
  (`v2.0.0-test.1`, only when asked).

### S-20 ✅ Services and installers (`a45a40c`, `27a2964`)
Optional: running as console apps (S-10) stays fully supported. Two services, `meshcore-api` and `meshcore-web`, with the website starting after the API:
- Windows: `tools/service/install-windows-service.ps1`;
- Linux: systemd units and `tools/deb/`;
- macOS: launchd.

When both are installed on the same computer, the installer sets the website password on both sides (as in S-14).
It runs the two commands **as each service's account**, because an encrypted value can only be read by the Windows
user (or Linux user) that encrypted it.

**Done when:** install, upgrade and uninstall work on Windows, Ubuntu (deb) and a Raspberry Pi, with both services
running after a reboot.

**Result:**
- **Windows** (`service\install-windows-service.ps1`, as Administrator from the unpacked zip):
  - copies both programs to `C:\Program Files\MeshCore Computer Client`;
  - creates the services `meshcore-api` and `meshcore-web`, each under its own virtual account
    (`NT SERVICE\meshcore-api`, `NT SERVICE\meshcore-web`). Both are Automatic, the website depends on the API, and
    both restart on failure;
  - adds a firewall rule for 5080/5443 on Private networks.
  - There's no way to run a command as a virtual account, so the website password is set up differently than on
    Linux. The script puts a new plain password into both `appsettings.json` files, readable only by Administrators,
    SYSTEM and that service. Each service encrypts it with its own keys on first start (S-11), and the script waits
    until both show `enc:v1:`.
  - Options: `-Radio`, `-NewWebsitePassword`, `-NoFirewall`, `-Uninstall`. An update keeps settings, the password
    and data. It refuses while the 1.x `MeshCoreComputerClient` service exists (S-21).
- **Linux:**
  - two systemd units in `tools/linux/`, each under its own system user, hardened, the website after the API;
  - `tools/linux/configure-services.sh`, shared by the `.deb` and the `.tar.gz` installer. It creates the users
    (`meshcore-api` joins `dialout`) and the folders, turns off a 1.x service, and sets up the website password. That
    runs the programs' own commands **as each service's user** (`runuser`), piped from one to the other, into
    `appsettings.Local.json` (mode 600).
  - The **`.deb` is back**: programs in `/opt/meshcore-computer-client/{api,web}`, settings in
    `/etc/meshcore-computer-client/{api,web}` (conffiles), data in `/var/lib/meshcore-computer-client/{api,web}`,
    `meshcore-cli` in `/usr/bin`. `apt remove` keeps data and settings; `purge` deletes them and the two users.
  - `service/install-linux-service.sh` in the `.tar.gz` installs the same layout (`--new-website-password`,
    `--uninstall`).
- **macOS** (`service/install-macos-service.sh`): two LaunchAgents running in place in the unpacked folder (RunAtLoad,
  KeepAlive), with the password set up through the same pipe as `start-platform.sh` (both run as you). It removes the
  quarantine flag. Options `--radio`, `--new-website-password`, `--uninstall`.
- **Packaging:** each package has a `service/` folder with its installer. Linux builds made where `dpkg-deb` exists
  also produce a `.deb`. The release again expects seven packages, and the release notes list the `.deb` files.
- **The install test** (`build/test-install.ps1`, run by `package.ps1 -TestInstall`) does install, check, update,
  check and uninstall on the runner itself. Each check confirms:
  - both run as their own accounts and are set to start at boot;
  - the API has the (simulated) radio;
  - 5080 redirects to HTTPS and the pages come through the API on 5443, static files included;
  - the password is encrypted on both sides.

  The update must keep the password, settings and the Admin made before it. On Linux it tests the `.deb` (including
  remove and purge), then the `.tar.gz` installer. A new CI job, **`installers`**, runs it on `windows-latest`,
  `ubuntu-latest`, `ubuntu-24.04-arm` and `macos-latest`. The release builds run it too.
- **Checked:** CI run #42 is green on all four install jobs, plus the tests and the Linux security suite. The first
  run (#41) passed every install and running check, but failed at making the test Admin: the password contained the
  username, which the API refuses. The same run's Windows test job failed with no failed test; it passed locally (413
  tests, Debug and Release) and on the rerun, and `build/test.ps1` now always annotates a failed run with its summary.
- **Not covered:**
  - **A real reboot.** The tests check that the services are enabled / Automatic / RunAtLoad, which is what starts
    them at boot.
  - **A physical Raspberry Pi.** The ARM run is Ubuntu 24.04 arm64 on GitHub, with the same `.deb` a Pi gets.
  - The Windows installer couldn't run on the user's PC (no admin there). It ran on GitHub's Windows runner.
- The install guides (`docs/install-windows.md`, `install-linux.md`, `install-macos.md`) are rewritten for the two
  programs and services. RUN-LOCAL, SETUP and WEBSITE-PASSWORD point to them.

### S-21 ✅ Upgrade from 1.x (`ca01820`, `7114092`)
On first start of 2.0, the installer or the API moves the 1.x data folder into place:
- the database, users, keys and JWT key go to the API;
- the LAN HTTPS CA and certificate go to the website.

The old service is removed. Everyone signs in again once.

**Done when:** a copy of a real 1.4 data folder upgrades with all messages, contacts, users, battery history and mute
settings intact, and phones still trust the site without reinstalling the certificate.

**Result:**
- **`MeshCore.Api import-1x --from <1.x data folder>`:**
  - copies the database with SQLite's backup API, so a WAL database comes over whole;
  - copies the users, **without the 1.x token-signing key**, so everyone signs in again once with the same password;
  - copies the radio setting;
  - decrypts the **certificate authority** with the 1.x key ring, read only (no new key is made there), and hands it to
    the website's data folder as `meshcore-ca.import.pfx`.

  1.x and 2.0 use the same Data Protection application name and purposes, so 2.0 reads 1.x's keys as they are.
  The command refuses to replace data the API already has without `--force`. Exit 5 means everything came over except
  the authority.
- **The website** takes an imported authority over on start. It saves it protected with its own keys, issues a new site
  certificate from it, deletes the import file, and logs that it did. Phones trust the authority, not the site
  certificate, so they keep trusting the site.
- **Installers:**
  - **Windows:** finds the `MeshCoreComputerClient` service and stops it. The 1.x keys are DPAPI-protected for
    LocalService, so the import runs as that account, as a one-off scheduled task, into a staging folder only it and
    Administrators can use. The installer then copies the radio setting and removes the 1.x service and its firewall
    rules. `-Import1x <folder>` handles a 1.x started by hand.
  - **`.deb`:** an upgrade from 1.x imports `/var/lib/meshcore-computer-client` and keeps the 1.x files in
    `/var/lib/.../1.x`. dpkg has already deleted the 1.x unit file while 1.x still runs, so the old service is stopped
    by name.
  - **`.tar.gz` (`/opt/meshcore`) and macOS (LaunchAgent `meshcore-computer-client`):** detected and imported the same way.
- **Tried with a copy of the user's real 1.4 data folder** (copied out without opening the running database; deleted
  afterwards). The import brought over 1,547 messages, 76 contacts, 4 channels, 5,147 battery readings, 9 read/mute
  markers and 1 user. After the 2.0 API started on it (radio unreachable, so nothing synced over it), every 1.x row in
  every table was in 2.0 unchanged. The users file was identical except for a new signing key. The exported authority
  has the same thumbprint as the CA the running 1.x serves to phones.
- **Tests:**
  - `Import1xTests` (4): everything comes over; without the 1.x keys, everything but the authority, and no key is made;
    `--force`; a wrong folder.
  - An HTTPS test: the website takes over an imported authority, and it stays its own on the next start.
- **CI upgrade test:** `build/test-install.ps1` installs the **real v1.4.0 release** the 1.x way on each runner: the
  Windows service, the `.deb`, and the macOS LaunchAgent. It sets the simulator in the 1.x settings, makes an Admin and a
  message, and notes the CA. Then it installs 2.0 over it and checks:
  - the 1.x service is gone;
  - the Admin signs in with the same password;
  - the message is there;
  - 2.0 connects to the simulator (the radio setting came over);
  - the website serves byte-for-byte the same CA.

  CI packages are now `2.0.0-ci.N`, so the `.deb` installs as an upgrade.
- **Checked:** run #46 is green on all jobs. Two fixes found on the way:
  - The Windows installer read the scheduled task's result while it was still queued (`267009`). It now waits.
  - `build/test.ps1` stopped silently in two runs. A stderr line no longer stops it, and anything that does becomes an
    annotation (`d2bd4cf`).
- **Not covered:** the `.tar.gz` 1.x → 2.0 upgrade isn't in the CI test (it shares the import and setup code with the
  `.deb`). No physical Raspberry Pi or phone was used: the CA check compares the certificate the website serves.
- Docs: new [UPGRADE-1X.md](UPGRADE-1X.md), linked from the install guides and SETUP.

### S-22 ✅ Two-machine setup guide *(parallel)* (`f23cdf3`, `53ead2f`)
New section in [SETUP.md](SETUP.md):
- the API on the computer with the radio, the website elsewhere;
- `Api:Internal` bind address and host names;
- HTTPS on the internal endpoint and the certificate thumbprint (S-15);
- moving the website password from one computer to the other safely (typed or pasted into the prompt, never sent by
  mail or chat), and changing it;
- firewall rule: 5082 only from the website's IP.

**Done when:** someone follows it on two real machines without asking questions.

**Result:**
- **The guide:** [SETUP.md, "Two computers"](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere). It
  covers:
  - the ports and who may reach them;
  - step-by-step instructions for Windows services, the Linux `.deb`, and by hand (console apps, macOS);
  - carrying the password: typed or pasted into the prompt, never sent by mail or chat;
  - changing the password;
  - host names and the thumbprint, and when the thumbprint changes;
  - the firewall: 5082 open only for the website's address (Windows rule, `ufw` example, a macOS caveat);
  - a problems table keyed to the website's own messages.

  WEBSITE-PASSWORD.md and UPGRADE-1X.md link to it. UPGRADE-1X.md also says where the 1.x authority goes with two
  computers.
- **Services needed new commands.** A service encrypts its password with its own account's keys, so running the
  password commands as yourself doesn't work for services.
  - **Windows:** `-Only api` installs the API alone. It makes its website endpoint HTTPS on the network and opens 5082
    for `-WebsiteAddress` only. Then it shows the website password once, with the exact `-Only web …` command to run
    (the thumbprint comes from the API's log). `-Only web -ApiUrl … -ApiThumbprint …` installs the website alone and
    asks for the password (hidden); the service encrypts it on first start. With `-Only`, only that program is stopped
    and replaced.
  - **Linux:** `configure-services.sh website-password` and `api-password` run each side's command as that service's
    user and restart it. Found while writing the guide: `meshcore-web.service` *Wants* the API, so on a website-only
    computer the API must be **masked**, not just disabled. Otherwise starting the website would start a second API
    that takes the radio.
- **Tried by hand on this PC:** two folders, the API with HTTPS on its website endpoint (loopback) and the website
  pinning its thumbprint. `website-password` showed the password and thumbprint; `api-password --stdin --thumbprint …
  --check` was accepted. The website connected its live-update relay over HTTPS, and its setup page came from the API.
- **CI** (run #49 green):
  - On the Windows runner: `-Only api`, then `-Only web` with the shown password and thumbprint. Checks that the API runs
    alone, 5082 is HTTPS and open for one address only, the website reaches the API with the certificate pinned, and
    uninstall removes the 5082 rule.
  - On Linux: `website-password` piped into `api-password --stdin`, with both services checked.

  Run #48 found that PowerShell unwrapped the one-item list under `-Only`; fixed in `53ead2f`.
- **Not done:** two physical machines. The steps ran on one computer (loopback, and a CI runner playing both sides).
  "Followed by someone without asking questions" needs a real try.

### S-23 ✅ Documentation pass (`920c8e3`)
- Update [README.md](../README.md) (ports table, REST API, Run, Develop) and [RUN-LOCAL.md](RUN-LOCAL.md) (remove the
  "applies from v2.0" note).
- Update [PLAN.md](PLAN.md) §2, §4, §5, §7 and §9 to describe the two apps as built.
- Update the status page (since removed).
- Update the install guides for Windows, Linux and macOS.
- Mark this list complete.

**Done when:** nothing in `docs/` describes the single `MeshCore.Host` as current.

**Result:**
- **README:** what the two programs are, status 2.0, the four ports with their settings (5081 `Local`, 5082
  `Internal`), and the release section with `v2.0.0` and the install tests. Run and Develop were already right.
- **RUN-LOCAL and WEBSITE-PASSWORD:** the "applies from v2.0" notes are gone.
- **PLAN:**
  - the header describes the two programs;
  - §2 has the layout with the five test projects and the scripts;
  - §4 covers the two endpoints, the website password and the audit log;
  - §5 says how the website calls the API (the "separate ports in one process" text is gone);
  - §7 shows both `appsettings.json` files;
  - §8 marks Phase 9 done;
  - §9 adds the decisions behind the split.
- **SPLIT-PLAN** is marked as history: where it differs from what was built, the guides are right.
- **SETUP:** settings per program and file, both data folders in the backup notes, 5082 in the ports table, and a
  troubleshooting line for a refused website password.
- **Install guides** (rewritten in S-20 and S-21): the Files tables no longer say `appsettings.json` holds the users
  (they're in the data folder), and each guide points to the two-computer guide.
- **STATUS:**
  - 2.0 is now current; code size counted again (16,651 lines of application code) and 418 tests (all passing).
  - Says plainly that 2.0 hasn't run against the Heltec yet (1.4 holds the radio) and that two computers weren't tried
    on two machines. PLAN had claimed Heltec tests for 2.0; corrected.
- **Checks:**
  - a script resolved every relative link and `#anchor` in README and `docs/` (none broken);
  - the setting names in the docs were checked against the code;
  - `MeshCore.Host` now appears only as history (1.x, the upgrade guide, SPLIT-PLAN and this list).
- **This list:** the count table at the top was stale (17 done); it now says 21 done, 1 to do.

### S-24 ✅ Release v2.0.0 (`3529c41`, tag `v2.0.0`)
- Release notes: what changed, the upgrade steps, and the sign-in-again note.
- Tag only when the owner asks.

**Done when:** the release has all packages and the upgrade has been done on the owner's own install.

**Result:**
- **Release notes** in [release-notes/v2.0.0.md](release-notes/v2.0.0.md): what changed, the upgrade on each system,
  and "everyone signs in again once". The Release workflow now puts a tag's own notes file first, before the download
  table and GitHub's change list.
- **Tagged `v2.0.0`** on `3529c41` when the owner asked. The Release run built and tested every platform.
  [The release](https://github.com/RickardPettersson/meshcore-computer-client/releases/tag/v2.0.0) has all 7 packages
  with their `.sha256` files: the win-x64 zip, 4 `.tar.gz` (Linux x64 and ARM, macOS Apple silicon and Intel) and
  2 `.deb`. It is the latest release (not a pre-release), and its notes start with the 2.0 notes.
- **Found by the owner's upgrade:** PowerShell refused `start-platform.ps1` from the downloaded zip as "not digitally
  signed" (the downloaded-from-the-internet mark). The Windows guide, RUN-LOCAL, UPGRADE-1X and the notes file now say
  to unblock the folder (`b55e1d8`), and the live release notes got the same line.
- **Three flaky CI checks** showed up after the release, on a docs-only commit; all fixed, none affect the packages:
  - the Windows installer now waits for a stopped service's process to exit before replacing it (`2418a50`);
  - the test summary no longer crashes on a failed test without a message (`2418a50`);
  - a security test waits for the API's thumbprint line (`661b467`).
- **The owner's own upgrade** (2026-12-12): 1.4 ran by hand from `C:\Tools\MeshCoreComputerClient`. The owner closed it,
  imported it into a new 2.0 folder with `import-1x`, and started it with `start-platform.ps1`. Checked afterwards:
  - all four ports answer: `/healthz` says Connected, 5080 redirects to HTTPS, and the sign-in page loads on 5443;
  - the website password is encrypted in both settings files;
  - the import brought over 1 user (Admin), 1,572 messages, 76 contacts, 4 channels, the battery history and 9 read
    markers;
  - the owner signed in with the 1.x password;
  - **2.0 connected to the Heltec** (V4.3, firmware v1.18.0, 192.168.1.212:5000), the first time 2.0 ran on real
    hardware, and new messages arrived after the upgrade;
  - the website serves the same CA as 1.x (SHA-1 `13B05A09…DD029`), so phones keep trusting it.

  The 1.x folder is left as it was. The upgrade used the console path, not the services.
