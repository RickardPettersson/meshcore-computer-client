# Plan: split into an API app and a website app (Phase 9)

*Started 2026-12-11 · Target release: **v2.0.0** · Tasks: [SPLIT-TASKS.md](SPLIT-TASKS.md)*

Today `MeshCore.Host` is one ASP.NET Core process that runs both the REST API and the MVC website. This plan splits it
into two separate applications that can run on the same computer or on two different machines, with a strongly secured
connection between them.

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
├─ MeshCore.Hosting/      NEW classlib: Serilog log files, Windows service/systemd, AppVersion, SelfCheck,
│                         certificate helpers (CA + certificate issuing, used by both apps)
├─ MeshCore.Api/          NEW Web API: Api/, Auth/, Radio/, Images/, Realtime/ (API hub), internal PKI
└─ MeshCore.Web/          NEW MVC: Web/, Views/, wwwroot/, libman.json, LAN HTTPS, browser hub + relay
tests/
├─ MeshCore.Api.Tests/    API tests (moved from MeshCore.Host.Tests)
├─ MeshCore.Web.Tests/    page tests, with the API running in-process behind the website
└─ MeshCore.Security.Tests/  the connection between the apps: mTLS, pinning, token binding, revocation
```

`MeshCore.Host` is deleted once both new apps run (task S-09). Rules that an architecture test enforces (task S-03):

- `MeshCore.Web` references **only** `MeshCore.Contracts` and `MeshCore.Hosting`. It never references `MeshCore.Data`,
  `MeshCore.Client` or `MeshCore.Api`.
- `MeshCore.Contracts` has no ASP.NET Core dependencies. It references only `MeshCore.Protocol` (pure, no I/O), for the
  shared protocol enums. `MeshCore.Data` references Contracts for the message enums it stores.

## 3. How the apps talk

```
                     LAN / phones                       internal link (mTLS)
Browser ──HTTPS 5443 + cookie──► MeshCore.Web ──HTTPS 5082, client cert + user JWT──► MeshCore.Api ──TCP 5000──► companion
                                       ▲                                                   │
                                       └────── SignalR client (service identity) ◄─────────┘
Scripts on the API computer ──bearer JWT──► 127.0.0.1:5081 (optional "local endpoint")
```

| Port | App | What | Default bind |
|---|---|---|---|
| 5080 | Web | Website over HTTP (redirects to HTTPS) | all interfaces |
| 5443 | Web | Website over HTTPS | all interfaces |
| 5082 | Api | **Internal endpoint** for the website: TLS 1.3, client certificate required | `127.0.0.1` (set to a LAN address when the apps are on different machines) |
| 5081 | Api | **Local endpoint** for your own scripts: bearer token, no client certificate | `127.0.0.1` only, can be turned off |

**Live updates:** `MeshCore.Web` keeps one SignalR client connection to the API hub, authenticated by its
certificate (a service identity, not a user). It forwards each event to the browsers connected to its own `/hubs/mesh`.
Events are the same for all users today (per-user unread state is fetched through normal calls), so one relay
connection is enough. When the relay is down, pages show "live updates paused" and reconnect with backoff.

## 4. Security design for the internal link

The goal: **someone who can reach the API's internal port, or steal one token, still can't use the API.**
Each layer below works on its own; together they cover each other's gaps.

### 4.1 Mutual TLS with a private certificate authority

- On first start, `MeshCore.Api` creates an **internal CA** (ECDSA P-256, 10 years). It is separate from the LAN HTTPS CA
  that phones install, so a phone-trusted certificate can never be used on the internal link.
  - The CA private key is stored encrypted with ASP.NET Data Protection (DPAPI on Windows, a key file with owner-only
    permissions on Linux and macOS).
  - The CA only signs internal certificates and never leaves the API computer.
- The CA issues the **API server certificate** (1 year, renewed automatically) with the configured host names and IPs
  as SANs.
- **Pairing** a website: `MeshCore.Api pair-web --name web1 --out web1.pfx` issues a **client certificate**
  (90 days, Extended Key Usage = client authentication only) and prints a one-time password for the `.pfx`.
  The installer runs this step automatically when both apps are on the same computer.
- **The API internal endpoint** (Kestrel):
  - TLS 1.3 only, and `ClientCertificateMode.RequireCertificate`.
  - The chain is validated against the **internal CA only**, using a custom trust store. The operating system's trust
    store is never used, so a public CA certificate is refused.
  - Each certificate is checked against an **allow-list of paired websites** (by SPKI hash), with a revocation list.
    A valid-looking certificate that was never paired, or was revoked, is refused during the TLS handshake,
    before any HTTP request is read.
- **The website side:**
  - Its `HttpClient` and SignalR client present the client certificate.
  - They accept the API's server certificate only if it chains to the pinned internal CA and matches the expected host.
  - No `DangerousAcceptAnyServerCertificateValidator`, anywhere, including Development.

### 4.2 Certificate-bound user tokens (RFC 8705)

- Every user still signs in with username and password. The API checks them and issues the user's JWT, as today.
- New: when the sign-in arrives over the internal endpoint, the API adds a `cnf` claim with the **thumbprint of the
  website's client certificate** (`x5t#S256`).
- The API accepts a bound token only over a TLS connection that presents that same certificate.
- Result: a JWT stolen from the website's cookie, memory or logs is **useless anywhere else**, including on the local
  endpoint.
- Tokens issued on the local endpoint (scripts) are not bound and are refused on the internal endpoint.

### 4.3 Service identity and authorization

- A paired website certificate maps to a **service principal** (`client_id` = pairing name) with one role,
  `WebFrontend`. It can:
  - call the anonymous auth endpoints on behalf of users (setup, sign-in);
  - subscribe to the hub relay.
- It **cannot** call any user endpoint without a user's token. A compromised website can't act without a signed-in user.
- **Client IP for lockout, rate limits and audit logs:**
  - The website sends the browser's IP in `X-MeshCore-Client-IP`.
  - The API trusts this header **only** from an authenticated website certificate. Everywhere else it is ignored.
  - This replaces today's "loopback is exempt from the sign-in rate limit" rule (`AuthSetup.cs`), which would be
    unsafe once the website runs on another machine.

### 4.4 Rotation and revocation

- The website renews its own client certificate over mTLS (`POST /internal/v1/renew`) after two thirds of its lifetime.
  The old certificate stays valid until it expires, so renewal never causes an outage.
- `MeshCore.Api revoke-web --name web1` revokes a website at once: its certificate and its bound tokens stop working.
- The API server certificate renews 30 days before it expires. The website keeps trusting it because it pins the CA,
  not the leaf certificate.

### 4.5 Hardening

- **Safe defaults:** the API refuses to start if the internal endpoint binds to a non-loopback address without
  `RequireCertificate`, or if the local endpoint binds to anything but loopback.
- **Separate key rings:** each app has its own Data Protection key ring and data folder.
  - The website's cookie keys never exist on the API computer.
  - The API's JWT signing key never exists on the website computer.
- **Request hygiene on the API:**
  - Kestrel request size and header limits, and a request timeout.
  - The existing problem+json errors, with no stack traces.
  - Security headers (`nosniff`, `no-store` on auth responses).
- **Audit log:** an audit log entry for every refused handshake, refused token, pairing, renewal and revocation.
  It never contains tokens, passwords or private keys.
- **Firewall guidance** in the setup guide: on two machines, allow port 5082 on the API computer only from the
  website computer's IP.

### 4.6 Considered and not chosen

| Option | Why not |
|---|---|
| Shared API key or shared secret header | Can be copied and replayed, and is hard to rotate. mTLS gives the same identity with a key that never leaves the machine. |
| HTTP message signing (RFC 9421) on every request | It adds little on top of mTLS plus bound tokens, and SignalR doesn't support it. |
| Reverse proxy / VPN only | Still recommended for exposing the **website** to the internet. The internal link must be safe on its own. |
| OAuth2 client-credentials server (IdentityServer, Keycloak) | Too heavy for a home install. The certificate is the client credential. |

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
- `start-platform.ps1` starts both in the right order and pairs them on first run.
- Windows services are optional.
- What's needed and how to start them is in [RUN-LOCAL.md](RUN-LOCAL.md). Task S-10 builds it, and S-19 ships it in
  the release zip.

## 6. Phases

Each phase ends with `main` building, all tests green and the app working. Releases are only tagged when asked.

| Phase | Tasks | Result |
|---|---|---|
| **9A Prepare** | S-01 … S-04 | Shared code in its own libraries, website using only the API: still one app, no behaviour change |
| **9B Split** | S-05 … S-10 | Two apps that run side by side over plain loopback HTTP (dev only); `MeshCore.Host` removed |
| **9C Secure link** | S-11 … S-18 | mTLS, pinning, pairing, bound tokens, service identity, rotation, hardening, security tests |
| **9D Ship** | S-19 … S-24 | Packages, services, upgrade from 1.x, documentation, v2.0.0 |

The detailed task list, with a "done when" for each task, is in [SPLIT-TASKS.md](SPLIT-TASKS.md).

## 7. Decisions taken in this plan (change them here if you disagree)

| Question | Decision |
|---|---|
| Project names | `MeshCore.Api` and `MeshCore.Web`, plus `MeshCore.Contracts` and `MeshCore.Hosting` for shared code |
| How it is run | Two Windows console apps on one computer, started together with `start-platform.ps1` ([RUN-LOCAL.md](RUN-LOCAL.md)). Services are optional. |
| Who talks to the radio | Only `MeshCore.Api`, over TCP to the companion (or USB) |
| Two machines supported? | Yes. Same machine stays the default, with the internal endpoint on loopback. |
| Link security | mTLS with a private CA, certificate-bound user tokens, and a service identity for the website |
| Keep a token-only API for scripts? | Yes, as the local endpoint on `127.0.0.1:5081`. It can be turned off with `Api:LocalEndpoint:Enabled=false`. |
| Who issues user tokens | Still the API. The website never sees password hashes or signing keys. |
| Version | v2.0.0 |
