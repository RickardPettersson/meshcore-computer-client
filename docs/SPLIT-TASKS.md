# Tasks: split into `MeshCore.Api` and `MeshCore.Web` (Phase 9)

The design and the reasons behind it are in [SPLIT-PLAN.md](SPLIT-PLAN.md). This is the working list.

**How to use this list**

- Do the tasks in order within a phase. Tasks marked *(parallel)* can be done at the same time as the one before them.
- When you start a task, change its status to `🔄 in progress` with your name. When it's done, change it to `✅ done`
  with the commit hash. Use `⛔ blocked` (with a reason) if you're stuck.
- Each task should be one commit, or a few, with all tests green (`dotnet test MeshCore.slnx`).
- A task is done only when everything under **Done when** is true.
- Keep [STATUS.md](STATUS.md) in step: its Phase 9 bar counts the ✅ tasks here.

| Status | Count |
|---|---|
| ✅ done | 10 |
| 🔄 in progress | 0 |
| ⬜ to do | 14 |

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
  - Until S-20 there are no service scripts in the package and no `.deb`. Those were built for one service, and S-20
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

### S-11 ⬜ Internal certificate authority in the API
Using the certificate code from S-02:
- On first start, create the internal CA (ECDSA P-256, 10 years), with its private key stored encrypted with Data
  Protection, and the API server certificate (1 year, SANs from `Api:Internal:HostNames`).
- Keep them in `<data>/internal-pki/`, separate from the LAN HTTPS CA.

**Done when:** tests show the CA key file can't be read without the key ring, and the server certificate chains to the CA.

### S-12 ⬜ mTLS on the API internal endpoint
- Kestrel on `Internal` requires TLS 1.3 and `ClientCertificateMode.RequireCertificate`.
- The custom chain validation uses the internal CA as the only trust anchor (`X509ChainTrustMode.CustomRootTrust`), with
  revocation checked against the API's own revocation list, not online CRL or OCSP.
- Plus an allow-list of paired website certificates by SPKI SHA-256.
- Refuse in the TLS handshake (`ClientCertificateValidation`), before HTTP.

**Done when:** the tests in S-18 for "no certificate", "certificate from another CA", "unpaired certificate from our CA"
and "expired certificate" all fail the handshake.

### S-13 ⬜ Pairing commands and website client
- API commands:
  - `MeshCore.Api pair-web --name <name> --out <file.pfx>` issues a 90-day client certificate (EKU client auth only),
    adds it to the allow-list and prints a one-time `.pfx` password;
  - `list-webs` and `revoke-web --name <name>`.
- Website:
  - `Web:Api:ClientCertificate` (path and password, or a Windows certificate store reference);
  - `Web:Api:TrustedCa` (the internal CA certificate, public part only);
  - an `HttpClientHandler` and SignalR client that present the certificate and pin the CA and host name.
- Nothing ever turns off certificate validation, including in Development.

**Done when:** a website paired with the commands connects, and an unpaired one gets a clear error in its log and on
its status page.

### S-14 ⬜ Service identity for the website
- A successful client-certificate handshake gives a `WebFrontend` principal (`client_id` = pairing name).
- It may call the anonymous auth endpoints and subscribe to the hub, and nothing else without a user token.
- `X-MeshCore-Client-IP` is trusted only from this principal (replacing the loopback rule from S-04).
- The relay (S-07) drops its service account and uses the certificate instead.

**Done when:** tests show the website certificate alone gets 401 on every user endpoint, and the relay works with no
service password.

### S-15 ⬜ Certificate-bound user tokens (RFC 8705)
- Tokens issued over the internal endpoint carry `cnf: { "x5t#S256": <website certificate thumbprint> }`.
- The JWT bearer handler rejects a bound token unless the current connection presents a matching client certificate.
- Tokens from the local endpoint are unbound and are refused on the internal endpoint.

**Done when:** tests show a token taken from the website is refused on the local endpoint and over a connection with
another paired certificate.

### S-16 ⬜ Local endpoint for scripts
- `Api:LocalEndpoint:Enabled` (default `true`), bound to loopback only. The API refuses to start if it is set to
  anything else.
- The README REST API section describes the two endpoints.

**Done when:** `curl` from the same computer works with a bearer token as in 1.x, and setting a LAN address stops
startup with a clear message.

### S-17 ⬜ Rotation, revocation and hardening
- Rotation:
  - the website renews its certificate over mTLS (`POST /internal/v1/renew`) at two thirds of its lifetime;
  - the API renews its server certificate 30 days before expiry.
- Revocation takes effect at once, for new handshakes and for tokens bound to the revoked certificate.
- Hardening:
  - Kestrel limits (body size, headers, request timeout) on the API;
  - `no-store` on auth responses;
  - startup refuses a non-loopback internal endpoint without mTLS;
  - separate Data Protection key rings per app.
- An audit log (its own Serilog file) records refused handshakes, refused tokens, pairing, renewal and revocation,
  never secrets.

**Done when:** a test that fakes the clock shows a website renewing without a failed request, and revocation cuts it off
within one request.

### S-18 ⬜ Security test suite *(parallel with S-12 … S-17, finished last)*
`MeshCore.Security.Tests` runs both apps on real loopback sockets. It covers:
- no client certificate;
- a certificate from a different CA;
- a certificate from our CA that was never paired;
- revoked, expired, and server-auth-only (wrong EKU) certificates;
- TLS 1.2 offered;
- the website talking to a fake API with another CA (it must refuse);
- a bound token replayed on the local endpoint;
- a spoofed `X-MeshCore-Client-IP`;
- a non-loopback local endpoint (startup refuses).

**Done when:** all pass in CI on Windows and Linux.

---

## Phase 9D: Ship v2.0.0

### S-19 ⬜ Packaging and release workflow
- `build/package.ps1` puts both apps in one package per platform (`api/` and `web/` folders, single-file each), plus
  `start-platform.ps1` (and a `start-platform.sh` for Linux and macOS).
- `release.yml` smoke-tests both: `--self-check`, then start both with the simulator, pair, and load `/healthz` and
  the sign-in page through the website.

**Done when:** a test tag (`v2.0.0-test.1`, only when asked) produces all packages and the smoke tests pass.

### S-20 ⬜ Services and installers
Optional: running as console apps (S-10) stays fully supported. Two services, `meshcore-api` and `meshcore-web`, with the website starting after the API:
- Windows: `tools/service/install-windows-service.ps1`;
- Linux: systemd units and `tools/deb/`;
- macOS: launchd.

The installer runs `pair-web` automatically when both are installed on the same computer, and stores the `.pfx` readable
only by the website's service account.

**Done when:** install, upgrade and uninstall work on Windows, Ubuntu (deb) and a Raspberry Pi, with both services
running after a reboot.

### S-21 ⬜ Upgrade from 1.x
On first start of 2.0, the installer or the API moves the 1.x data folder into place:
- the database, users, keys and JWT key go to the API;
- the LAN HTTPS CA and certificate go to the website.

The old service is removed. Everyone signs in again once.

**Done when:** a copy of a real 1.4 data folder upgrades with all messages, contacts, users, battery history and mute
settings intact, and phones still trust the site without reinstalling the certificate.

### S-22 ⬜ Two-machine setup guide *(parallel)*
New section in [SETUP.md](SETUP.md):
- the API on the computer with the radio, the website elsewhere;
- `Api:Internal` bind address and host names;
- pairing and copying the `.pfx` safely, then deleting the copy;
- firewall rule: 5082 only from the website's IP;
- how to revoke.

**Done when:** someone follows it on two real machines without asking questions.

### S-23 ⬜ Documentation pass
- Update [README.md](../README.md) (ports table, REST API, Run, Develop) and [RUN-LOCAL.md](RUN-LOCAL.md) (remove the
  "applies from v2.0" note).
- Update [PLAN.md](PLAN.md) §2, §4, §5, §7 and §9 to describe the two apps as built.
- Update [STATUS.md](STATUS.md).
- Update the install guides for Windows, Linux and macOS.
- Mark this list complete.

**Done when:** nothing in `docs/` describes the single `MeshCore.Host` as current.

### S-24 ⬜ Release v2.0.0
- Release notes: what changed, the upgrade steps, and the sign-in-again note.
- Tag only when the owner asks.

**Done when:** the release has all packages and the upgrade has been done on the owner's own install.
