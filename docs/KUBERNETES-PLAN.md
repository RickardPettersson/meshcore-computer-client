# Plan: the API and website in Kubernetes (Phase 13)

*Approved by the owner, 2026-12-14. Decisions in §8. Earlier notes: [BRIDGE-PLAN.md](BRIDGE-PLAN.md) §8 and
[DATABASE-PLAN.md](DATABASE-PLAN.md) §7.*

**Goal:** the API and the website run in a Kubernetes cluster, deployed with Argo CD, while the radio stays at home with
the radio bridge. Three parts, in this order:

1. **No local files:** what the API keeps in files today moves into the database, with an automatic move for existing
   installs and a guide for moving an install from a computer into a cluster.
2. **Container images** for the API and the website, built and published with every release.
3. **Argo CD example files** and a full deployment guide: every setting, every secret, every `kubectl` command.

## 1. Where we are

What the two programs keep in their data folders today (`api/data`, `web/data`):

| File or folder | Program | What it is | In the cluster |
|---|---|---|---|
| `meshcore.db` | API | Messages, contacts, channels, routes (SQLite) | MySQL since Phase 12 |
| `appsettings.auth.json` | API | Users, password hashes, roles, refresh tokens | **Into the database (K-01)** |
| `keys/` | API | Data Protection keys: sign-in tokens, encrypted settings, the internal certificate's key | **The sign-in keys into the database (K-02)**; the folder stays for the settings' passwords (§2) |
| `internal-https/internal.pfx` | API | The API's own certificate that the website pins (S-15) | Not used: plain HTTP inside the cluster (§8); stays a file on computer installs (§2) |
| `keys/` | Website | The website's own keys: sign-in cookies, encrypted settings | **The sign-in keys into the database through the API (K-02)**; the folder stays for the settings' passwords |
| `https/` | Website | The LAN certificate and its authority, for phones on the home network | Not used: the ingress has the certificate |
| `logs/` (`meshcore-*.log`, `audit-*.log`) | Both | Daily log files and the security audit log | Off: logs go to the console, `kubectl logs` reads them |
| `appsettings.json`, `appsettings.Local.json` | Both | Settings, passwords as `enc:v1:` | Environment variables from a ConfigMap and Secrets |

The bridge's files (`status.json`, its logs) stay at home with the bridge.

Already in place: `/healthz` on the API, the database waiting and retrying when MySQL starts later (D-04), MySQL with its
password from a setting (Phase 12), the bridge dialling out to the API over a WebSocket (Phase 11).

## 2. Part A: the files into the database

### Users (K-01)

- A new table set for the users, in both databases (SQLite and MySQL migrations): users, their roles, password hashes and
  refresh tokens, the same content as `appsettings.auth.json`. The `IUserStore` interface stays; a database store
  replaces `JsonUserStore`.
- **For every install, not only containers:** one way of storing users is less to test and keeps a computer install and a
  cluster install the same. SQLite installs get the users in `meshcore.db`.
- **The automatic move:** on the first start of the new version, if `appsettings.auth.json` exists and the users table is
  empty, the API copies the users in, checks the count, and renames the file `appsettings.auth.json.moved-to-database`
  (kept as a backup, never read again). The log says how many users moved. If the table already has users, the file
  is left alone and the log warns.
- `migrate-database` (D-03) copies the users along with the rest, so SQLite → MySQL moves them too.
- Everything that changes users today (the setup page, the admin's user page, `change-password`) works against the
  database.

### The sign-in keys (K-02)

- The **sign-in keys** (the Data Protection key ring behind the token-signing key and the website's cookies) go into a
  `KeyRings` table, one ring per program (`api`, `web`), the same in both databases. A small repository of our own
  rather than Microsoft's EF Core package: it keeps the two rings apart and needs no second `DbContext`.
- **Keys at rest:** on Windows they stay encrypted with DPAPI before they are stored, as today. On Linux and in
  containers they are stored as they are today in the `keys` folder: readable by whoever can read the database. A new
  optional setting encrypts them with an RSA certificate (`MeshCore:KeyCertificate`: `Path` and `Password` for a
  `.pfx`, or `Path` and `KeyPath` for PEM files as in a Kubernetes TLS Secret). The guide says what that protects and
  when it's worth it.
- **What stays a folder (changed while building K-02):** the passwords in the settings files (`enc:v1:`) are
  decrypted when a program starts, before the database can be reached, and the database's own password is one of them.
  So the `keys` folder stays for those, and for the files encrypted with it: the internal certificate
  (`internal-https/`, needed when Kestrel starts) and the website's LAN certificate (`https/`). In a cluster none of
  them is used (passwords come from Secrets, plain HTTP inside, the ingress has the certificate), so nothing is
  written there.
- **The website's keys go through the API:** the website reads and stores its key ring with an endpoint on the API
  (`/api/v1/website/keys`, the website password only), in its own ring. Its own HTTP client, without the user's token,
  so reading a cookie never needs that cookie. More than one website replica shares one key ring. Its keys are
  encrypted the same way as the API's before they leave the website.
- **The automatic move:** on the first start, when the API's ring in the database is empty, the key files in its `keys`
  folder are copied in (before the users move, as they encrypt the token-signing key), so tokens and sign-ins carry
  on. The website sends its key files the first time it needs a key and the API has none for it. The folders stay.
- **Keys don't move between computers.** On Windows they are tied to the service account, and what they protect can be
  made again: sign-ins (everyone signs in again), the internal certificate (made again; the website's pin is updated),
  encrypted settings (in a cluster they come from Secrets). So `migrate-database` doesn't copy them, and a cluster starts
  with new keys. The guide says this.

### Containers: settings, logs, health (K-03)

- A container mode, set in the images (`MeshCore__Container=true`): logs only to the console, no log files, no Windows
  service or systemd integration, no LAN certificate, listening on `0.0.0.0:8080` inside the pod.
  - **As built:** the API's website endpoint on `8080` and, with `MeshCore:Connection = bridge`, its bridge endpoint on
    `8083` (the ingress sends `/bridge/v1/link` there), both plain HTTP, which only container mode allows. The scripts'
    endpoint stays on `127.0.0.1:5081` (`kubectl port-forward` reaches it). The website on `8080`, HTTPS off. These
    come right after the settings files, so environment variables still change them.
  - Behind the ingress, both programs take the browser's or bridge's address and the scheme from `X-Forwarded-For` (the
    last one) and `X-Forwarded-Proto`: sign-in limits and blocked addresses work per browser, and cookies are marked
    secure. Only in container mode.
  - The data folder is only made when it can be (read-only root file system). SQLite in container mode with nowhere to
    write stops the start and says to use MySQL or mount a volume.
- **The audit log** goes to the console too, with its own marker (`AUDIT`), so a log collector can keep it apart.
  Every line has an ISO 8601 time with its offset.
- **Passwords as plain environment variables** are accepted in container mode (they come from Secrets) and are never
  written back to a file.
- The website gets `/healthz` (the API has it). Both answer the probes without signing in.
- **The first Admin account:** today the first visitor to the website creates it. On a public host name anyone could get
  there first, so in container mode the setup page asks for a one-time setup code from a Secret
  (`MeshCore__SetupCode`). Without the code set, the setup page stays closed.
  - **As built:** the code works outside container mode too: when it's set, setup asks for it. Wrong codes go to the
    audit log, and the sign-in rate limit applies. `GET /api/v1/auth/setup-required` says whether a code is needed or
    setup is closed; the API's start-up warning says the same.

## 3. Part B: container images

### The images (K-04)

- Two images, built from the same publish output as the packages:
  - `ghcr.io/rickardpettersson/meshcore-computer-client-api`
  - `ghcr.io/rickardpettersson/meshcore-computer-client-web`
- Base: Microsoft's `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled` (no shell, no package manager).
  Run as a non-root user (uid 1654, the image's `app` user), read-only root file system, port 8080.
- Two architectures in one tag: `linux/amd64` and `linux/arm64` (a Raspberry Pi cluster works).
- `Dockerfile`s in `build/docker/`. They copy what `build/package.ps1` already publishes, so the images and the packages
  hold the same programs.
- CI builds both images on every push without publishing them, starts each one and checks `/healthz`.
- **As built:**
  - Base `mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled-extra`, not `aspnet`: the programs are already
    self-contained, so the image needs only what .NET needs from the system; `-extra` adds ICU and time zone data, which
    the programs use. Still no shell or package manager.
  - The programs unpack their native libraries (SQLite, SkiaSharp) on start, to `/tmp/.net`
    (`DOTNET_BUNDLE_EXTRACT_BASE_DIR`): a pod with a read-only root file system needs a writable `/tmp` that isn't
    `noexec`: an `emptyDir` (K-07) is fine; Docker's `--tmpfs` needs `:exec`, as CI #142 showed.
  - `build/docker/build-images.ps1 -Version … -Runtime linux-x64|linux-arm64 [-Test]` packages, copies the package's
    `api` and `web` folders to `artifacts/docker/<arch>/`, and builds both images there; the Dockerfiles only copy, so
    either architecture builds on any machine (K-05 builds both into one tag).
  - The CI job `images` runs on a PC and an ARM runner. With `-Test` it runs the images read-only, with only `/tmp`
    writable, no capabilities: the API with SQLite and nowhere to write stops and says why; the API (SQLite on a tmpfs,
    the simulator) and the website on one network answer `/healthz`, the website reaches the API over plain HTTP, its
    setup page asks for the code, a wrong code is refused and the right one makes the Admin, the website's keys are in
    the API's database, both run as uid 1654, and neither logs an error.

### Publishing with each release (K-05)

- The release workflow gets an `images` job: after the packages are built, it builds both images for both architectures
  and pushes them to GitHub's package registry (ghcr.io) with the workflow's own token (`packages: write`).
- Tags: `2.4.0`, `2.4` and `latest`. A pre-release (`2.4.0-beta.1`) gets only its own tag.
- The release text gets the two `docker pull` lines and a link to the Kubernetes guide.
- The packages are made public once (a setting on GitHub, done by the owner), so a cluster can pull without a password.
- **As built:**
  - `release.yml` job `images` (not waiting for `package`, since v2.4.0-beta.1 waited on a Mac runner that never
    came), on a PC and an ARM runner: `build/docker/build-images.ps1 -Test`, the
    same test as CI; on a tag it pushes `<version>-amd64` / `<version>-arm64` with the workflow's token.
  - Job `images-publish` (tags only) joins them with `docker buildx imagetools create` into one tag per version
    (plus `2.4` and `latest` for a full release), then pulls it. The GitHub Release waits for it, so a release never
    names images that aren't there. The `-amd64`/`-arm64` tags stay in the registry; they are what the joined tag points
    to.
  - A manual run builds and tests the images but pushes nothing.
  - The release text gets the two `docker pull` lines; the link to the Kubernetes guide appears once
    `docs/KUBERNETES.md` exists (K-09).
  - Only a tag can check the push itself (the first one makes the two packages on ghcr.io, private until the owner
    makes them public).

### The bridge and a real certificate (K-06)

- The cluster's ingress has a public certificate (for example from Let's Encrypt through cert-manager), renewed every 90
  days, so the pin changes. The bridge gets a second way to trust the API: **the system's certificate authorities plus the
  host name check**, chosen when no thumbprint is set and the address is `wss://`. Pinning stays for the home setup.
- The bridge's guide gets the cluster case: `ApiUrl` = `wss://meshcore.example.com/bridge/v1/link`.
- **As built:** the bridge already took the system's authorities and the host name when no thumbprint was set; K-06
  makes it a tested, documented way:
  - `Bridge:Api:CertificateAuthority`: a PEM file of a cluster's own authority, trusted as well as the system's (the
    name is still checked); not together with a thumbprint. It also stands in for the system's store in the tests, as
    adding a test authority there would need admin.
  - A refusal says why: the name (with the host it expected) or the authority, and what to do in either case.
  - `api-password --check` checks the same way. SETUP.md has "An API in a Kubernetes cluster".

## 4. Part C: the Argo CD example files

### The manifests (K-07)

In `deploy/kubernetes/`, as a Kustomize base (Argo CD reads Kustomize directly):

| File | What it is |
|---|---|
| `namespace.yaml` | The `meshcore` namespace |
| `api.yaml` | StatefulSet with **one** replica (the radio link can only be held once), its Service, probes on `/healthz` |
| `web.yaml` | Deployment and Service for the website, probes on `/healthz` |
| `ingress.yaml` | One host: the website on `/`, the bridge link on `/bridge/v1/link` to the API |
| `networkpolicy.yaml` | Only the website and the ingress reach the API; only the API reaches MySQL |
| `config.yaml` | A ConfigMap with the settings that aren't secret (database provider and server, website address, radio name…) |
| `kustomization.yaml` | Lists the above and the image tags, so an upgrade is one line |
| `mysql/` (optional) | A MySQL 8.4 StatefulSet with a volume, for a cluster without a managed database |

In `deploy/argocd/`:

| File | What it is |
|---|---|
| `application.yaml` | An Argo CD `Application` that points at `deploy/kubernetes` in this repository at a release tag |
| `application-mysql.yaml` | The same for the optional MySQL |
| `README.md` | How to copy them into your own Git repository and change the host name and tags |

**As built (K-07):**
- The namespace enforces the "restricted" Pod Security Standard. Both programs run as uid 1654 with a read-only root
  file system, no capabilities and the runtime's seccomp profile; each gets an `emptyDir` on `/tmp` for the native
  libraries. MySQL runs as its image's own user (999) for the same rules.
- The API is a StatefulSet with one replica and a Service with two ports (`http` 8080 for the website, `bridge` 8083
  for the ingress). `/healthz` answers whenever the program runs, so the probes only restart a hung program, never one
  waiting for MySQL or the radio.
- `config.yaml`: `MeshCore__Connection = bridge`, `Database__Provider = MySql`, the connection string without its
  password, and `Web__ApiBaseUrl = http://meshcore-api:8080`.
- Secrets: `meshcore-database` (`password`, `root-password` for the optional MySQL), `meshcore-passwords`
  (`website-password`, `bridge-password` and `setup-code`, the last two optional), `meshcore-tls` for the ingress.
- The ingress has ingress-nginx's annotations for long WebSockets (an hour) and 16 MB bodies (photos); the NetworkPolicy
  expects the controller in the `ingress-nginx` namespace (one line to change).
- `components/key-certificate`: a Kustomize component that mounts the TLS Secret `meshcore-key-certificate` in both
  programs and sets `MeshCore__KeyCertificate__Path`/`KeyPath`.
- The optional MySQL is its own Kustomization (and Application, with `prune: false`) with a 5 GB volume.
- CI job `manifests`: a kind cluster checks everything with `kubectl apply --dry-run=server`, failing on any warning
  (Pod Security included), also with the component, and the Applications against Argo CD's own CRD.

**Secrets are never in Git.** The manifests name them (`meshcore-database`, `meshcore-passwords`,
`meshcore-key-certificate`); they are made with `kubectl create secret`, and Argo CD leaves them alone.

### The test in CI (K-08)

A CI job starts a throwaway cluster (kind, Kubernetes in Docker), loads the images built in that run, makes the secrets
with the same `kubectl` commands the guide shows, applies the manifests with MySQL, and checks:
- both pods become ready, and the API reports MySQL up to date;
- the Admin account is created with the setup code from the Secret, a wrong code is refused, and signing in works;
- a bridge outside the cluster, with the simulator as its radio, connects through the ingress and the website shows the
  simulated radio;
- the API pod is deleted, comes back, and the user and messages are still there (nothing was on the pod's disk).

**As built (K-08):** `build/kubernetes/test-cluster.ps1`, run by the CI job `cluster` after building this run's
images: a kind cluster (`build/kubernetes/kind.yaml`, ports 80/443, kind's network enforcing the NetworkPolicies) with
ingress-nginx; the Secrets made with the README's commands; a test authority signs the ingress's certificate for
`meshcore.test`. The bridge is the Linux package's, outside the cluster, trusting that authority through
`Bridge:Api:CertificateAuthority` (so K-06's chain check runs on Linux too). The API is reached with `kubectl
port-forward` to its scripts endpoint; the website through the ingress, as a browser would.

## 5. Part D: the guide (K-09)

`docs/KUBERNETES.md`, written for someone who has a cluster and Argo CD but has never seen this app:

1. **What runs where:** a drawing of the cluster (ingress, website, API, MySQL) and the home (bridge, radio).
2. **Before you start:** a cluster (amd64 or arm64), Argo CD, an ingress controller, cert-manager or another certificate,
   a host name, MySQL (in the cluster with the example files, or managed).
3. **Every setting:** a table of each environment variable (name, example, required or not, which program), for
   example `Database__Provider`, `Database__ConnectionString`, `Api__Website__Password`, `Web__Api__Password`,
   `Api__Bridge__Password`.
4. **Every secret, with the commands:** `kubectl create namespace`, `kubectl create secret generic …` for each one, how to
   make good passwords, how to check them (`kubectl get secret … -o jsonpath`) and how to change one later.
5. **Deploying with Argo CD:** `kubectl apply -f deploy/argocd/application.yaml`, what Argo CD shows, how to sync.
6. **The first user:** open the website and create the Admin account with the setup code from step 4.
7. **The bridge at home:** its settings for the cluster, the password from step 4, and checking that it's linked.
8. **Moving an existing install into the cluster:** update it to 2.4 first (its users move into `meshcore.db`), then
   `kubectl port-forward` to MySQL and run `migrate-database` from the computer; then switch the bridge over. What
   doesn't move (the keys) and what that means (everyone signs in again).
9. **Upgrades** (change the tag, sync), **backups** (`mysqldump` through `kubectl exec`), **logs** (`kubectl logs`),
   **the self-check** (`kubectl exec … self-check`), and what to do when a pod doesn't start.

## 6. Testing

- Unit and API tests for the database user store and key store, on SQLite and on MySQL (the `mysql` CI job).
- Tests for the automatic move: users and keys moved once, files renamed, a second start changes nothing, an existing
  table leaves the file alone, a broken file stops the start with a clear message.
- The install tests (Windows, Linux, macOS) update from 2.3.0 to the new version and check that the users moved and that
  signing in still works.
- The image smoke test (K-04) and the cluster test (K-08).
- This PC has no Docker, so images and the cluster are only tested in CI. The hands-on run in a real cluster is the
  owner's (K-10).

## 7. Tasks

| Task | What | Done when |
|---|---|---|
| K-01 ✅ (`c0bf14d`) | Users in the database, with the automatic move and `migrate-database` copying them | Tests on SQLite and MySQL; install tests sign in after the update |
| K-02 ✅ (`39a1634`) | The sign-in keys in the database, and the website's through the API; optional certificate protection (the settings' keys and the internal certificate stay files, §2) | Tests; a restarted API keeps sign-ins; keys stay DPAPI-protected on Windows |
| K-03 ✅ (`104ac60`) | Container mode: plain HTTP to the API, console logs and audit, plain passwords from the environment, the website's `/healthz`, the setup code | Tests; the program runs with no writable folder |
| K-04 ✅ (`5e4f5ff`) | Dockerfiles, CI builds and smoke-tests both images on both architectures | CI green, both images answer `/healthz` |
| K-05 ✅ (`1b9cc25`, fixes `6aa99c4`, `f677e63`) | The release workflow publishes the images to ghcr.io | A pre-release tag publishes images that pull and start |
| K-06 ✅ (`06106b5`) | The bridge trusts a public certificate (system CAs and host name) | Tests with a test authority; the bridge guide has the cluster case |
| K-07 ✅ (`c298e12`) | Kustomize manifests, optional MySQL, Argo CD Applications | `kubectl apply --dry-run=server` passes in CI |
| K-08 ✅ (`c52675f`, fixes `126c2f3`, `72ad775`, `8eb36c4`) | CI cluster test in kind | The checks in §4 pass |
| K-09 ✅ (`3447713`, tests `56d046b`, fixes `29b9b7d`, `aaf03ca`) | `docs/KUBERNETES.md` and the release notes | Every command in it was run by K-08 or by hand in kind |
| K-10 | The owner's own cluster | **The owner, by hand**, as D-08 |

Not in this phase (§8): picking up a bridge session after a short network drop (BRIDGE-PLAN §8),
and more than one API replica (not possible with one radio link).

## 8. Decisions (agreed with the owner, 2026-12-14)

1. **The website's keys go through the API** into the database (a small internal endpoint behind the website password).
   The website keeps no files and can run more than one replica.
2. **Kustomize** for the example files: plain YAML that Argo CD reads directly.
3. **The images are hosted on GitHub:** its package registry, ghcr.io, shown on the repository's page under
   *Packages*. The release workflow publishes with its own token; no other account is needed.
4. **Website → API inside the cluster: plain HTTP** on the cluster network, still with the website password, and a
   NetworkPolicy that lets only the website in. Pinning stays for computer installs.

5. **Bridge session resume** after a short network drop (BRIDGE-PLAN §8) comes **later**, not in this phase.

## 9. Results

**K-01** (`c0bf14d`, fix `4778176`): the users in the database.
- New tables `Users` and `AuthValues` (the protected token-signing key), with a migration for SQLite and for MySQL
  (`UsersInDatabase`). User names are unique ignoring case in the database too.
- `DatabaseUserStore` replaces `JsonUserStore` (which now only reads the old file). It keeps the whole set in memory and
  saves only the rows that changed, in one transaction, run inside MySQL's retry strategy (CI #133 found that MySQL
  refuses a transaction started outside it).
- **The move:** once the database is up to date on start (before the API answers), a users file is moved in when the
  database has no users: stored, read back, compared, and the file renamed `appsettings.auth.json.moved-to-database`.
  The file's token key comes along, so earlier sign-ins stay valid. A database that already has users leaves the file
  alone, with a warning. A file that can't be read, or has a name twice, stops the start with its path.
- A token key made with other encryption keys (a database copied from another computer) is replaced, with a warning:
  everyone signs in again. `migrate-database` copies `Users` and `AuthValues`.
- Tests: 10 new (the move, a second start, a file left alone, an earlier backup kept, a broken file, a name twice,
  row-level saves, the case-insensitive name in the database, the replaced token key, the API moving the file on start
  and its Admin signing in); the stored-password test reads the database; the copy test copies users. 702 tests pass.
- Install tests: CI packages are now `2.4.0-ci.N`, so an update from 2.3.0 is an upgrade. On Linux (PC and ARM) the
  2.3.0 `.deb`'s Admin signs in after updating to the new `.deb`, and the log says the users moved. The 1.4.0 upgrades
  (Windows, Linux, macOS) check that the imported users file was moved in. CI #134: every job green except macOS, which
  GitHub cancelled for lack of a runner (as in CI #125), so the macOS check hasn't run yet.
- By hand: on a scratch copy of the owner's API data (a consistent read-only copy of the database and the users file,
  deleted afterwards), the new API moved 1 user, kept the file renamed and brought the database up to date. The token
  key was replaced, as expected, because the keys folder wasn't copied.

**K-02** (`39a1634`): the sign-in keys in the database, the website's through the API.
- New table `KeyRings` (ring, name, XML), one ring per program (`api`, `web`), migration `KeysInDatabase` for SQLite and
  MySQL. The XML column is `longtext` on MySQL: a `varchar(16384)` in utf8mb4 is over MySQL's row limit. Elements are
  only added, never replaced. `migrate-database` doesn't copy them (§2).
- **Changed from the plan:** the `keys` folders stay. The passwords in the settings files are decrypted before the
  database can be reached (the database's password is one of them), and the internal and LAN certificates are needed
  when Kestrel starts, so those keep the folder's key ring. The folders aren't renamed; nothing is written there in a
  cluster. The sign-in keys (the token-signing key's protection, cookies, form tokens) are what moved.
- The API's ring: `DatabaseKeyRepository`. On start, when its ring is empty, the key files are copied in before the
  users move, so the old token key still opens. The website's ring: `ApiKeyRepository` over
  `/api/v1/website/keys` (the website password only; a signed-in Admin gets 403), with its own HTTP client without the
  user's token. It sends its old key files the first time it needs a key, and retries the rest if the API goes away
  part way. While the API can't be reached it throws "API unreachable", so pages say so and retry.
- `MeshCore:KeyCertificate`: an RSA `.pfx` (`Path`, `Password`) or PEM certificate and key (`Path`, `KeyPath`, as in a
  Kubernetes TLS Secret) encrypts new keys; DPAPI on Windows otherwise, plain elsewhere, as before. A certificate that
  can't be used stops the start with its reason.
- Data Protection's start-up preload is left out in both programs (`WithoutKeyPreload`, called just before `Build()`,
  because cookies and form tokens add it back). Starting the website before the API logged a long error otherwise.
- Tests: 13 new (the table, a new start reading the same keys, the folder copied once, the certificate as `.pfx` and
  PEM, DPAPI on Windows, bad certificates, the endpoint's access rules, the API with no key folder, no preload, a
  second website accepting the first one's sign-in with neither keeping key files, the website's folder sent to the
  API, the API down and back). 715 tests pass.
- Install test: on Linux (PC and ARM), a token from 2.3.0 still works after the update, and the log says the keys were
  copied. CI #136: every job green except macOS, which GitHub cancelled again for lack of a runner.
- By hand: on a scratch copy of the owner's API data, this time with its keys folder (deleted afterwards, with two
  older copies left in the scratch folder), the API copied 1 key and moved 1 user with no token-key warning, so the
  old token key still opened. A website started first with an empty data folder logged only its usual "retrying",
  then served the sign-in page with its key in the API's database and no `keys` folder of its own.

**K-03** (`104ac60`): container mode and the setup code.
- `MeshCore:Container = true`: the API's website endpoint on `0.0.0.0:8080`, its bridge endpoint on `8083` with the
  bridge, plain HTTP (only container mode allows it off loopback); the scripts' endpoint stays on `127.0.0.1:5081`.
  The website on `8080`, HTTPS off. These sit right after the settings files, so the environment overrides them.
- Console only, ISO 8601 times; audit events marked `AUDIT` instead of the audit file; no Windows service or systemd
  hooks; no settings file written (plain passwords used as they are); `X-Forwarded-For`/`-Proto` from the ingress used,
  so limits work per browser and cookies are secure. The data folder is made only when it can be; SQLite with nowhere
  to write stops the start with a message.
- The website's `/healthz`: anonymous, before the setup redirect, and answers while the API is down (a restart
  wouldn't help).
- `MeshCore:SetupCode`: setup asks for it whenever it's set; wrong codes are a 403 and an audit event; container mode
  without one keeps setup closed, and the setup page and the start-up warning say how to set it.
  `setup-required` reports both, and `POST /auth/setup` takes an optional `setupCode`.
- Tests: 11 new (binding rules, defaults under the environment, the code on the API and the page, setup closed,
  setup unchanged without a code, no log files, plain values not written back, the website's probe with the API down,
  secure cookies behind the ingress). 726 tests pass. CI #138: every job green, macOS included this time, so the
  macOS update check from K-01 has run too.
- By hand (Release builds, container mode, fresh data, ports overridden to loopback 25080–25082 by environment):
  both probes answered, setup asked for the code, a wrong code got 403 and an `AUDIT` line, no log or key folders.
- Not yet checked: a truly read-only file system. That comes with the image smoke test (K-04), which runs the images
  as they will run in a pod.

**K-04** (`5e4f5ff`, fixes `b8d6d91`, `fcd2dda`, `5cce475`): the container images.
- `build/docker/api.Dockerfile` and `web.Dockerfile` on `runtime-deps:10.0-noble-chiseled-extra` (§3, as built), the
  package's programs copied in, container mode on, uid 1654, native libraries unpacked to `/tmp/.net`, the base
  image's `ASPNETCORE_HTTP_PORTS` cleared (Kestrel warned that it overrides it).
- `build/docker/build-images.ps1` packages, stages `artifacts/docker/<arch>/` and builds both images; `-Test` runs them
  as a pod would and checks them (§3). On a failed test it puts each container's state and last log lines in CI
  annotations, readable without signing in.
- The CI job `images` on a PC and an ARM runner. It took four runs: a PowerShell parse error (`"$stage:"`, CI #140);
  then the API couldn't load SQLite's native library from Docker's `noexec` tmpfs (CI #141, #142, found through the
  new annotations). CI #143: every job green, both images included, so the read-only file system from K-03 is now
  checked too: the API with SQLite and nowhere to write stops with its message.
- Not done here: publishing, one tag for both architectures (K-05).

**K-05** (`1b9cc25`, fixes `6aa99c4`, `f677e63`): the release workflow publishes the images (§3, as built).
- It took three pre-release tags:
  - `v2.4.0-beta.1` (run 27) published nothing: GitHub had no Apple-silicon Mac runner, the `osx-arm64` package was
    cancelled, and the image jobs waited for it. Fix `6aa99c4`: the image jobs no longer wait for the packages (the
    GitHub Release still does).
  - `v2.4.0-beta.2` (run 28): both images built and passed the test, arm64 was pushed, the amd64 push failed in 7 s;
    the reason is only in the signed-in log. Fix `f677e63`: each push is tried three times and its errors are
    annotations. Neither tag has a GitHub Release; beta.2 left `2.4.0-beta.2-arm64` tags in the registry.
  - `v2.4.0-beta.3` (run 29): every job green, the amd64 push worked first time, the GitHub pre-release has the 14
    files and the two `docker pull` lines.
- Checked from here without signing in: `ghcr.io/rickardpettersson/meshcore-computer-client-api:2.4.0-beta.3` and
  `-web:2.4.0-beta.3` are public and each is one index with `linux/amd64` and `linux/arm64` (plus the build
  attestations). Each architecture's image was started and checked by the pod-like test before it was pushed, and the
  joined tag was pulled by `images-publish`; this computer has no Docker to start them again.

**K-06** (`06106b5`): the bridge trusts a public certificate, or a cluster's own authority (§3, as built).
- Tests: 4 new with a test authority (links with it, and `--check` accepts it; refuses a certificate for another name
  even from it; refuses an unknown authority before anything is sent, with the reason; the authority file checked at
  start). 730 tests pass. CI #150: every job green.
- Not covered: the bridge tests run only in CI's Windows job, so the custom-authority chain hasn't run on Linux or
  macOS (.NET builds it with OpenSSL there); a real Let's Encrypt certificate comes with K-08/K-10.

**K-07** (`c298e12`): the Kustomize manifests, the optional MySQL, the key-certificate component and the Argo CD
Applications with their README (§4, as built).
- CI #152: every job green, the new `manifests` job first time: the API server took the app, MySQL, the app with the
  component and both Applications with no error or warning, so the pods meet the namespace's "restricted" rules.
- Not checked yet: that it all runs (pods ready, MySQL up, the bridge through the ingress, a restart losing nothing);
  that's K-08. The README's commands get run there too.

**K-08** (`c52675f`, fixes `126c2f3`, `72ad775`, `8eb36c4`): the cluster test in CI (§4, as built).
- CI #157: every job green, `cluster` included. In the kind cluster: ingress-nginx, this run's images, the Secrets
  with the README's commands, MySQL and both programs ready under the "restricted" rules with the NetworkPolicies on;
  the API reports MySQL up to date; through the ingress the setup page refuses a wrong code (an `AUDIT` line) and makes
  the Admin with the Secret's; signing in works; the packaged bridge with the simulator links from outside through
  the ingress, trusting the test authority on Linux (K-06's chain check) and the name; the Device page shows the
  bridge and MySQL; after the API pod is deleted, the new one has the user, the message, the old token still works,
  the website session still works and the bridge links again.
- The fixes were all in the test: PowerShell's web cmdlets refused form posts on a session (CI #154, #155), so the
  website is driven with curl; the message check failed on an empty list (CI #156). In #156 the messages filtered to
  channel 0 came back empty; the check now looks in all messages, which found it, so the channel filter was not
  looked into further.
- Seen, not fixed: MySQL 8.4.13 logs one `[ERROR] Can't find error-message file …errmsg.sys` at start (running as
  its own user, uid 999); it starts and works. The website logs "can't connect to the API's hub; retrying" while the API
  waits for MySQL, then connects.

**K-09** (`3447713`; tests `56d046b`; fixes `29b9b7d`, `aaf03ca`): `docs/KUBERNETES.md` (the nine parts of §5), the
2.4.0 release notes (`docs/release-notes/v2.4.0.md`), links from README and SETUP.
- Every command in the guide runs in CI. The `cluster` job gained: a Secret read back, a password changed by replacing
  the Secret and restarting both, the setup code removed, the self-check through `kubectl exec`, `kubectl logs`, a
  `mysqldump` backup and its restore, the bridge's `api-password --api-url … --check` through the ingress, and
  `migrate-database` moving a real 2.4 SQLite install (the package's API with the simulator, users included) into the
  cluster's MySQL through `kubectl port-forward`. A new `argocd` job installs Argo CD in kind, makes the Secrets with the
  guide's commands, applies the two Applications pointed at the commit, and waits for both to be Synced and Healthy
  and for the website through the ingress (with the published 2.4.0-beta.3 images the files name).
- Differences from the guide, said there: the restore and the migration go into scratch databases (the guide's go
  into `meshcore`, before the app starts); the key-certificate component is checked by `manifests`, not run.
- Found on the way: the example MySQL (as its own user) has no socket where its tools look, so the guide's commands
  use `-h 127.0.0.1`, and back up as root; `kubectl kustomize | grep -q` under `pipefail` made `manifests` flaky.
- CI #162: `cluster`, `argocd` and every other job green except `test`, where the bridge's stop test failed on timing
  again (as in CI #146; the third flaky test with the hub test and `A_link_without_a_hello…`).

**Released in v2.4.0** (2026-12-15, release run #30, tag on `fecca6b`, where the example files name 2.4.0): all 7
packages with checksums, KUBERNETES.md, DATABASE.md and UPGRADE-1X.md now in them (`146306b`); the images as `2.4.0`,
`2.4` and `latest`, PC and ARM. The first attempt's Apple-silicon Mac package got no runner (as in CI #164, #166 and
#167) and was cancelled, so the release waited; the owner's re-run built it and published the release. CI #167 on the
tag: every job green but that same Mac job, the `argocd` job included, with the 2.4.0 images.

**The owner's own update** (2026-12-15): their 2.2.1 install (SQLite, the Heltec over WiFi, started with
`start-platform.ps1`) moved to 2.4.0 in a new folder, with its `appsettings.json` files and `data` folders copied in. The
API's first start logged the database up to date, the keys copied in (keys: 1) and the users moved (users: 1), and
renamed the users file `appsettings.auth.json.moved-to-database`. Nobody had to sign in again; the radio and the
messages carried on.
