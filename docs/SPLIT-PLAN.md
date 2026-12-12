# Plan: split into an API app and a website app (Phase 9)

*Started 2026-12-11 · Target release: **v2.0.0** · Tasks: [SPLIT-TASKS.md](SPLIT-TASKS.md)*

> **Done.** This is the plan as it was written, kept as history: "today" below means 1.x. The platform as built is
> described in [PLAN.md](PLAN.md), [SETUP.md](SETUP.md) and [WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md); where they
> differ from this plan, they are right. Each task's result in [SPLIT-TASKS.md](SPLIT-TASKS.md) says what changed.

In 1.x, `MeshCore.Host` is one ASP.NET Core process that runs both the REST API and the MVC website. This plan splits it
into two separate applications that can run on the same computer or on two different machines, with a secured
connection between them: a generated website password, stored encrypted in both programs' settings (§4).

> **Changed 2026-12-11:** the link was first planned as mutual TLS with a private certificate authority. At the owner's
> request it is now HTTP Basic with a generated website password, stored encrypted in both `appsettings.json` files.
> Phase 9C was rewritten to match (S-11 to S-16; S-17 and S-18 were removed).

| New app | Kind | Owns |
|---|---|---|
| **`MeshCore.Api`** | ASP.NET Core Web API (.NET 10, controllers) | The **TCP connection to the companion radio** over the network (or USB). It is the only app that talks to the radio. Also the SQLite database, users and passwords, JWTs, image uploads, battery logging, console chat, the API SignalR hub |
| **`MeshCore.Web`** | ASP.NET Core MVC (.NET 10, Razor views) | Pages, `wwwroot`, the browser's sign-in cookie, the LAN HTTPS certificate for phones, the browser SignalR hub |

## 1. Why this is a manageable change

The website is already a **Backend-for-Frontend**. It never touches the radio or the database directly: every page
calls the API over HTTP through `MeshApiClient`, carrying the user's JWT ([PLAN.md §5](PLAN.md#5-website--aspnet-mvc-as-a-bff-backend-for-frontend)).
So the split is mostly moving files. The new work is in four places:

1. **Shared code** that both sides use today through namespaces: the API contracts (`Api/Contracts.cs`, `Api/AdvancedContracts.cs`),
   claim, role and policy names (`Auth/`), and hosting helpers (`Hosting/`: log files, service support, version, HTTPS certificates).
2. **Live updates.** Browsers connect to `/hubs/mesh`, which the same process feeds from radio events. After the split, the
   website has to receive those events from the API and pass them on.
3. **The connection between the two apps.** Today it is loopback HTTP inside one computer. After the split it may cross a
   network, so it must be authenticated and encrypted in both directions (section 4).
4. **Packaging.** Two executables per platform, two services, and an upgrade path from 1.x.

## 2. Target layout

```
src/
├─ MeshCore.Protocol/     (unchanged)
├─ MeshCore.Client/       (unchanged)
├─ MeshCore.Data/         (unchanged; used only by MeshCore.Api)
├─ MeshCore.Contracts/    NEW classlib: request/response records, enums, claim/role/policy names, hub event names
├─ MeshCore.Hosting/      NEW classlib: Serilog log files, Windows service/systemd, AppVersion,
│                         certificate helpers, encrypted settings (enc:v1 values, used by both apps)
├─ MeshCore.Api/          NEW Web API: Api/, Auth/, Radio/, Images/, Realtime/ (API hub), website password check
└─ MeshCore.Web/          NEW MVC: Web/, Views/, wwwroot/, libman.json, LAN HTTPS, browser hub + relay
tests/
├─ MeshCore.Api.Tests/    API tests (moved from MeshCore.Host.Tests)
├─ MeshCore.Web.Tests/    page tests, with the API running in-process behind the website
└─ MeshCore.Security.Tests/  both programs as processes, attacked over loopback: website password, tokens, lockout, logs
```

`MeshCore.Host` is deleted once both new apps run (task S-09). Rules that an architecture test enforces (task S-03):

- `MeshCore.Web` references **only** `MeshCore.Contracts` and `MeshCore.Hosting`. It never references `MeshCore.Data`,
  `MeshCore.Client` or `MeshCore.Api`.
- `MeshCore.Contracts` has no ASP.NET Core dependencies. It references only `MeshCore.Protocol` (pure, no I/O), for the
  shared protocol enums. `MeshCore.Data` references Contracts for the message enums it stores.

## 3. How the apps talk

```
                     LAN / phones                       internal link (website password)
Browser ──HTTPS 5443 + cookie──► MeshCore.Web ──5082, Basic auth + user token──► MeshCore.Api ──TCP 5000──► companion
                                       ▲                                              │
                                       └────── SignalR client (website identity) ◄────┘
Scripts on the API computer ──bearer JWT──► 127.0.0.1:5081 (optional "local endpoint")
```

| Port | App | What | Default bind |
|---|---|---|---|
| 5080 | Web | Website over HTTP (redirects to HTTPS) | all interfaces |
| 5443 | Web | Website over HTTPS | all interfaces |
| 5082 | Api | **Internal endpoint** for the website: every request needs the **website password** (HTTP Basic) | `127.0.0.1`. HTTPS is required when it binds to a LAN address (two computers) |
| 5081 | Api | **Local endpoint** for your own scripts: bearer token only, the website password is refused | `127.0.0.1` only, can be turned off |

**Live updates:** `MeshCore.Web` keeps one SignalR client connection to the API hub. It signs in with the website
password (the website's own identity, not a user) and forwards each event to the browsers connected to its own
`/hubs/mesh`. Events are the same for all users today (per-user unread state is fetched through normal calls), so one
relay connection is enough. When the relay is down, pages show "live updates paused" and reconnect with backoff.

## 4. Security design for the internal link

The goal: **someone who can reach the API's internal port, or steal one user token, still can't use the API.**
It is kept simple enough to set up by hand: one generated password, stored encrypted on both sides.
How to set it up: [WEBSITE-PASSWORD.md](WEBSITE-PASSWORD.md).

### 4.1 The website password

- **Generated, not chosen:** `MeshCore.Api website-password` makes 32 random bytes (256 bits) and writes them as
  43 characters (base64url). A password typed by hand is accepted only if it is at least 32 characters long.
- **Username:** fixed per installation, `Api:Website:Username` (default `website`). It is not a secret; it makes
  the log readable and keeps the standard Basic format.
- **Sent as HTTP Basic** (`Authorization: Basic …`) on every request from the website to the internal endpoint,
  including the SignalR relay. Only `/healthz` answers without it.
- **Checked in constant time:** the API compares SHA-256 of the received and the stored password with
  `CryptographicOperations.FixedTimeEquals`. A slow password hash isn't needed: the password is 256 random bits, not
  something a person chose.
- **Never logged:** the `Authorization` and `X-MeshCore-User` headers are removed from request logging, errors and the
  audit log.

### 4.2 Stored encrypted in both `appsettings.json` files

| Program | Setting | Value in the file |
|---|---|---|
| Api | `Api:Website:Password` | `enc:v1:CfDJ8…` |
| Web | `Web:Api:Password` | `enc:v1:CfDJ8…` (a different string: another key ring) |

- `enc:v1:` values are encrypted with **ASP.NET Data Protection**, purpose `MeshCore.Settings.v1`, using **each
  program's own key ring** in its `data\keys` folder. On Windows the key ring is protected with **DPAPI** for the
  Windows user the program runs as.
- So the same password is stored as two different encrypted strings. Each can be read only by that program, on that
  computer, as that Windows user. A copied `appsettings.json` (a backup, a screenshot, a commit) gives nothing away.
- **Easy by hand:** a plain value (no `enc:` prefix) is accepted once: on start the program encrypts it, rewrites the
  value in the file, and logs that it did. If the file can't be written, it logs a warning and runs with the plain
  value.
- **Lost keys:** if the `data\keys` folder is deleted or the program moves to another computer or user, the value can't
  be decrypted. The program says so and how to fix it: make a new password (the old one is useless anyway).
- **Linux and macOS:** there is no DPAPI, so the key ring is a file readable only by the program's user (permissions
  600). The encryption still keeps the password out of `appsettings.json`, but someone who can read the `data\keys`
  folder as that user can decrypt it. The guide says so.
- **From source:** both programs also load an optional, git-ignored `appsettings.Local.json` (after `appsettings.json`).
  The commands write there when run from source, so a password never lands in a tracked file.

### 4.3 Two identities on one request

- The **website** is identified by the password: a `WebFrontend` principal (`client_id` = the username). With only
  that, it may:
  - call the anonymous auth endpoints on behalf of a browser (setup, sign-in);
  - subscribe to the hub relay.
- The **user** is identified by their JWT, which the website sends in its own header, `X-MeshCore-User: <token>`
  (the `Authorization` header carries the website password).
- A user endpoint needs **both**. A website that knows the password still can't act without a signed-in user, and a
  stolen user token can't be used without the password.
- **Tokens stay where they were issued:** tokens issued over the internal endpoint get the audience `meshcore-web` and
  are accepted only there, with the website password. Tokens from the local endpoint (scripts) get `meshcore-local`
  and are refused on the internal endpoint. So a token taken from the website's cookie is useless on 5081.
- **Client IP for lockout, rate limits and audit logs:** the website sends the browser's IP in `X-MeshCore-Client-IP`.
  The API believes it **only** on a request with the right website password (replacing today's loopback rule from
  S-04). Everywhere else it is ignored.

### 4.4 Wrong, missing and changed passwords

- **Not set up yet:** the API logs how to make the password and answers every internal request except `/healthz`
  with 503 "website password not set up". The website shows a page saying which command to run, like the "API
  unreachable" page from S-10.
- **Wrong password:** 401, with no `WWW-Authenticate` realm, so a browser that reaches 5082 never shows a sign-in box.
  The website shows "The API refused the website password" and logs it.
- **Guessing:** after 5 wrong passwords from one IP address within a minute, that address gets 429 for 5 minutes.
  Every refusal goes to the audit log.
- **Changing it (rotation):** run `website-password` again, give the website the new one, and restart both.
  `start-platform.ps1 -NewWebsitePassword` does it all on one computer. Do it if the password may have leaked.
  There is no grace period with two valid passwords. The restart takes a few seconds, which is fine at home.

### 4.5 Transport

- **Same computer (default):** the internal endpoint is plain HTTP on `127.0.0.1`. Only programs on this computer can
  reach it, and reading loopback traffic on Windows needs administrator rights. Those already beat any link security.
- **Two computers:** Basic auth over plain HTTP on a network would send the password readably, so:
  - the API **refuses to start** if the internal endpoint binds to a non-loopback address without HTTPS;
  - with HTTPS, the API makes its own certificate for the internal endpoint (the certificate code from S-02, separate
    from the LAN HTTPS certificate phones trust). `website-password` also prints its SHA-256 thumbprint;
  - the website **pins** that thumbprint (`Web:Api:CertificateThumbprint`) and refuses any other certificate. Nothing
    turns off certificate validation, including in Development;
  - firewall guidance: allow 5082 on the API computer only from the website computer's IP.

### 4.6 Hardening

- **Safe defaults:** the API refuses to start if the local endpoint binds to anything but loopback, or the internal
  endpoint binds to a LAN address without HTTPS (§4.5).
- **Separate key rings:** each app has its own Data Protection key ring and data folder.
  - The website's cookie keys and its copy of the password never exist on the API computer, and the API's never on
    the website's.
  - The API's JWT signing key never exists on the website computer.
- **Request hygiene on the API:**
  - Kestrel request size and header limits, and a request timeout.
  - The existing problem+json errors, with no stack traces.
  - Security headers (`nosniff`, `no-store` on auth responses).
- **Audit log:** its own log file, with an entry for every refused password, blocked address, refused token, and
  password change. It never contains tokens or passwords.

### 4.7 Considered and not chosen

| Option | Why not |
|---|---|
| Mutual TLS with a private certificate authority (the previous plan) | Strongest, but certificates, pairing, renewal and revocation are a lot to set up and understand at home. The owner chose a password that is easy to generate and set by hand. Bound to the link by §4.3 and §4.5, it covers the same threats for one computer, and for two with HTTPS. |
| Storing only a hash of the password on the API side | The API only needs to check it, so a hash would also work. Chosen: encryption on both sides as asked, so both files look the same and one rule covers both. A DPAPI-protected key ring already keeps it from being read elsewhere. |
| An API key in a custom header | Same strength as Basic, but non-standard. Basic is what every HTTP tool understands. |
| HTTP message signing (RFC 9421) on every request | Adds little over a password on loopback or pinned HTTPS, and SignalR doesn't support it. |
| Reverse proxy / VPN only | Still recommended for exposing the **website** to the internet. The internal link must be safe on its own. |
| OAuth2 client-credentials server (IdentityServer, Keycloak) | Too heavy for a home install. |

## 5. Upgrade from 1.x

- The existing data folder belongs to the **API**: `meshcore.db`, `appsettings.auth.json`, Data Protection keys and the
  JWT key all stay with it.
- The **website** gets a new data folder. The LAN HTTPS CA and site certificate move to it, so phones keep trusting the site.
- Everyone signs in again once, because cookies from 1.x can't be read by the new website.
- The installers remove the old single service and install two (`meshcore-api`, `meshcore-web`), with the website
  depending on the API.
- This is a breaking change in how the app is installed, so the release is **v2.0.0**.

## 5a. Running everything on one computer

Running the whole platform on your own Windows computer stays the main way to use it.
- Both apps are plain **console applications**: start them, watch the log, and press Ctrl+C to stop.
- `start-platform.ps1` starts both in the right order, and on first run gives both the same new website password.
- Windows services are optional.
- What's needed and how to start them is in [RUN-LOCAL.md](RUN-LOCAL.md). Task S-10 builds it, and S-19 ships it in
  the release zip.

## 6. Phases

Each phase ends with `main` building, all tests green and the app working. Releases are only tagged when asked.

| Phase | Tasks | Result |
|---|---|---|
| **9A Prepare** | S-01 … S-04 | Shared code in its own libraries, website using only the API: still one app, no behaviour change |
| **9B Split** | S-05 … S-10 | Two apps that run side by side over plain loopback HTTP (dev only); `MeshCore.Host` removed |
| **9C Secure link** | S-11 … S-16 | Encrypted settings, the website password on both sides, website identity, one-step setup, HTTPS for two computers, security tests |
| **9D Ship** | S-19 … S-24 | Packages, services, upgrade from 1.x, documentation, v2.0.0 |

The detailed task list, with a "done when" for each task, is in [SPLIT-TASKS.md](SPLIT-TASKS.md).

## 7. Decisions taken in this plan (change them here if you disagree)

| Question | Decision |
|---|---|
| Project names | `MeshCore.Api` and `MeshCore.Web`, plus `MeshCore.Contracts` and `MeshCore.Hosting` for shared code |
| How it is run | Two Windows console apps on one computer, started together with `start-platform.ps1` ([RUN-LOCAL.md](RUN-LOCAL.md)). Services are optional. |
| Who talks to the radio | Only `MeshCore.Api`, over TCP to the companion (or USB) |
| Two machines supported? | Yes. Same machine stays the default, with the internal endpoint on loopback. |
| Link security | HTTP Basic with a generated website password, stored encrypted (Data Protection, DPAPI on Windows) in both `appsettings.json` files; user tokens only valid through the link they were issued on; HTTPS with a pinned certificate when the programs are on two computers |
| Keep a token-only API for scripts? | Yes, as the local endpoint on `127.0.0.1:5081`. It can be turned off with `Api:LocalEndpoint:Enabled=false`. |
| Who issues user tokens | Still the API. The website never sees password hashes or signing keys. |
| Version | v2.0.0 |
