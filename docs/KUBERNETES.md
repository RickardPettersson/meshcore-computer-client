# MeshCore Computer Client in Kubernetes

This guide runs MeshCore Computer Client in a Kubernetes cluster with Argo CD: the website and the API in the
cluster, the radio at home next to a small computer running the radio bridge. **This is the recommended way to run
it:** nothing at home is reachable from the internet, the website has a public certificate that phones trust as it is,
and the pods can restart or move at any time because all data is in MySQL. It's written for someone who knows their
cluster and Argo CD but hasn't seen this app before. Other ways to run it: [SETUP.md](SETUP.md).

Every command here is run by the project's CI in a throwaway cluster (kind) on every change, except where it says so.

## 1. What runs where

```
 Internet / your network                    The cluster (namespace meshcore)
 ───────────────────────                    ─────────────────────────────────────────────────────────────
                                            ┌─────────────────────┐
  Browser  ── https://meshcore.example.com ─┤ Ingress (your       │── /            ──▶ meshcore-web (website)
                                            │ controller, TLS)    │                          │ plain HTTP, website password
  Home:                                     │                     │                          ▼
  radio ── USB/Wi-Fi ── MeshCore.Bridge ─── │                     │── /bridge/v1/link ──▶ meshcore-api (one replica)
                       wss://…/bridge/v1/link└─────────────────────┘                          │
                                                                                             ▼
                                                                            MySQL (meshcore-mysql, or your own)
```

- **The API** (`meshcore-api`, a StatefulSet with **one** replica): the radio link, the database and the REST API. The
  radio can only be held once, so it never runs twice, even during an upgrade.
- **The website** (`meshcore-web`): what people use. It reaches everything through the API, with the website password.
- **MySQL**: all data: messages, contacts, users, and the sign-in keys. Nothing is kept on the pods' disks, so a pod
  can be deleted at any time.
- **The radio bridge** (`MeshCore.Bridge`) at home: a small program next to the radio (a Raspberry Pi is enough). It
  connects out to the cluster over `wss://` through the ingress, so nothing at home needs to be reachable from outside.

The images (both `linux/amd64` and `linux/arm64`) are on GitHub's registry:
`ghcr.io/rickardpettersson/meshcore-computer-client-api` and `ghcr.io/rickardpettersson/meshcore-computer-client-web`.
They run as a non-root user with a read-only file system.

## 2. Before you start

- A Kubernetes cluster, PC or ARM nodes (a Raspberry Pi cluster works), with `kubectl` access.
- **Argo CD** in the cluster (the namespace `argocd`).
- **An ingress controller.** The example files are made for **ingress-nginx** in the namespace `ingress-nginx`; another
  works with two changes (section 4).
- **A certificate for your host name**, normally from **cert-manager** with Let's Encrypt. The bridge needs a
  certificate it can trust, so a public one is simplest.
- **A host name** pointing at your ingress, for example `meshcore.example.com`.
- **MySQL 8.0 or 8.4**: the example MySQL in the cluster (`deploy/kubernetes/mysql`), or a server you have.
- At home: the radio, best with the WiFi companion firmware ([HELTEC-V4-WIFI.md](HELTEC-V4-WIFI.md) for a Heltec V4),
  and an always-on computer on the same network for the bridge, from the release packages (Windows, Linux, macOS,
  Raspberry Pi).

The files are in this repository: [`deploy/kubernetes`](https://github.com/RickardPettersson/meshcore-computer-client/tree/main/deploy/kubernetes) (Kustomize) and
[`deploy/argocd`](https://github.com/RickardPettersson/meshcore-computer-client/tree/main/deploy/argocd) (the two Applications).

## 3. The settings

The programs take their settings from environment variables (`:` in a setting's name becomes `__`). The example files
set them from a ConfigMap (`deploy/kubernetes/config.yaml`) and from Secrets; you only change the ConfigMap when your
setup differs.

| Variable | Example | Needed | Program | Where it comes from |
|---|---|---|---|---|
| `MeshCore__Connection` | `bridge` | yes | API | ConfigMap. `bridge` for the radio bridge; or the radio's address if the cluster can reach it (`192.168.1.212:5000`) |
| `Database__Provider` | `MySql` | yes | API | ConfigMap |
| `Database__ConnectionString` | `Server=meshcore-mysql;Database=meshcore;User=meshcore` | yes | API | ConfigMap. Without the password |
| `Database__Password` | | yes | API | Secret `meshcore-database`, key `password` |
| `Api__Website__Password` | | yes | API | Secret `meshcore-passwords`, key `website-password` |
| `Web__Api__Password` | (the same) | yes | website | Secret `meshcore-passwords`, key `website-password` |
| `Web__ApiBaseUrl` | `http://meshcore-api:8080` | yes | website | ConfigMap |
| `Api__Bridge__Password` | | with the bridge | API | Secret `meshcore-passwords`, key `bridge-password` |
| `MeshCore__SetupCode` | | until the first Admin exists | API | Secret `meshcore-passwords`, key `setup-code` |
| `MeshCore__KeyCertificate__Path`, `…__KeyPath` | `/etc/meshcore/key-certificate/tls.crt` | no | both | The optional component (section 9) |
| `MeshCore__Container` | `true` | set in the images | both | Container mode: console logs, plain HTTP inside the cluster, nothing written to disk |

Other settings from [SETUP.md](SETUP.md) (battery log, route map, photos…) work the same way, for example
`BatteryLog__Interval=00:30:00` on the API.

## 4. The Secrets

Passwords are never kept in Git, and Argo CD doesn't touch these Secrets. Make each password long and random, and keep
a copy in your password manager:

```bash
openssl rand -hex 24
```

Make the namespace and the Secrets:

```bash
kubectl create namespace meshcore

# The database: "password" for the meshcore user (the API uses it too); "root-password" only for the example MySQL.
kubectl -n meshcore create secret generic meshcore-database \
  --from-literal=password='<database password>' \
  --from-literal=root-password='<MySQL root password>'

# The website password (both programs), the radio bridge's password, and the one-time code for the first Admin.
kubectl -n meshcore create secret generic meshcore-passwords \
  --from-literal=website-password='<at least 32 characters>' \
  --from-literal=bridge-password='<at least 32 characters>' \
  --from-literal=setup-code='<a code you type once>'
```

The ingress's certificate goes in the Secret `meshcore-tls`. With cert-manager, uncomment the annotation in
`deploy/kubernetes/ingress.yaml` and name your ClusterIssuer; it makes the Secret. Or make it yourself:

```bash
kubectl -n meshcore create secret tls meshcore-tls --cert tls.crt --key tls.key
```

**Check a Secret:**

```bash
kubectl -n meshcore get secret meshcore-passwords -o jsonpath='{.data.setup-code}' | base64 -d
```

**Change a password later:** replace the Secret with every key it should keep (the setup code only while there's no
Admin yet), then restart both programs:

```bash
kubectl -n meshcore create secret generic meshcore-passwords \
  --from-literal=website-password='<new>' --from-literal=bridge-password='<…>' \
  --dry-run=client -o yaml | kubectl apply -f -
kubectl -n meshcore rollout restart statefulset/meshcore-api deployment/meshcore-web
```

A new bridge password also goes to the bridge at home (section 7).

**Another ingress controller than ingress-nginx:** change the namespace in `deploy/kubernetes/networkpolicy.yaml` to
your controller's (the API and the website only accept connections from it), and give it the equivalent of the
`nginx.ingress.kubernetes.io` annotations in `ingress.yaml`: WebSockets kept open for an hour, and bodies up to 16 MB
(photos).

## 5. Deploying with Argo CD

Copy `deploy/argocd/application-mysql.yaml` and `deploy/argocd/application.yaml` to the Git repository with your Argo CD
Applications, and change:

- `targetRevision`: the release to run, the newest tag on the
  [Releases page](https://github.com/RickardPettersson/meshcore-computer-client/releases) (for example `v2.4.3`). The
  manifests at that tag name that release's images.
- The host name in `application.yaml` (twice, in its patch).
- Without the example MySQL: leave out `application-mysql.yaml`, and point `Database__ConnectionString` at your server
  with another patch in `application.yaml`. The database and its user must exist; the API makes the tables. The
  password is still `password` in the Secret `meshcore-database` (section 4; `root-password` isn't needed then):

  ```yaml
          - target:
              kind: ConfigMap
              name: meshcore-config
            patch: |-
              - op: replace
                path: /data/Database__ConnectionString
                value: Server=mysql.example.com;Database=meshcore;User=meshcore
  ```

Apply the MySQL Application first (if you use it). If you're moving an existing install, do that now (section 8),
before the app ever starts. Then the app:

```bash
kubectl apply -n argocd -f application-mysql.yaml
kubectl apply -n argocd -f application.yaml
```

Argo CD shows both as **Synced** and, once the pods are up, **Healthy**. They sync by themselves when the files at
`targetRevision` change. The MySQL Application never prunes, so its volume isn't removed by accident.

```bash
kubectl -n argocd get applications
kubectl -n meshcore get pods
```

## 6. The first user

Open `https://meshcore.example.com/`. The setup page asks for the **setup code** from section 4: give it, and create
the first **Admin** account. Without the code nobody can create it, so a public host name is safe while the app has no
users. A wrong code is refused and written to the log as an `AUDIT` line.

Once you have the account, remove the code (it's only used while there are no users):

```bash
kubectl -n meshcore patch secret meshcore-passwords --type json -p '[{"op":"remove","path":"/data/setup-code"}]'
```

More users: as an Admin, on the website's **Settings → Users** page.

## 7. The radio bridge at home

Install the release package on the computer next to the radio and set up the bridge as in
[SETUP.md, "Radio bridge"](SETUP.md#radio-bridge-the-radio-on-another-computer-than-the-api), with two differences:

- The API's address is `wss://meshcore.example.com/bridge/v1/link`: the host name, through the ingress.
- **No thumbprint.** The cluster's certificate is renewed every 90 days, so the bridge trusts it the way a browser does:
  signed by an authority the computer trusts, and for that name. If your cluster signs with an authority of its own,
  see [An API in a Kubernetes cluster](SETUP.md#an-api-in-a-kubernetes-cluster).

The bridge password is `bridge-password` from section 4. Each command asks for it (paste it; nothing shows).

**As a service that starts with the computer**, in the unzipped release folder:

- Windows, in an Administrator PowerShell:

  ```powershell
  .\service\install-windows-service.ps1 -Only bridge -ApiUrl wss://meshcore.example.com/bridge/v1/link -Radio 192.168.1.212:5000
  ```

- Linux (`.deb`): set `Bridge:Radio:Connection` in `/etc/meshcore-computer-client/bridge/appsettings.json`, then

  ```bash
  sudo /opt/meshcore-computer-client/configure-services.sh bridge-api-password --api-url wss://meshcore.example.com/bridge/v1/link --public-certificate --check
  ```

- macOS: `./service/install-macos-service.sh --only bridge --api-url wss://meshcore.example.com/bridge/v1/link --radio <radio>`

With a cluster authority of its own, add its certificate (a PEM file): `-ApiCertificateAuthority ca.pem` (Windows),
`--certificate-authority ca.pem` instead of `--public-certificate` (Linux, a file `meshcore-bridge` can read), or
`--api-certificate-authority ca.pem` (macOS).

**By hand**, in the bridge's folder:

```bash
./bridge/MeshCore.Bridge api-password --api-url wss://meshcore.example.com/bridge/v1/link --public-certificate --check
```

It saves the password encrypted, and asks the API through the ingress whether it's right (`accepted.`). Set
`Bridge:Radio:Connection` to your radio (`auto`, `COM11`, `/dev/ttyACM0` or `192.168.1.212:5000`) and start the bridge
(`./bridge/MeshCore.Bridge`; Windows: `.\bridge\MeshCore.Bridge.exe`).

Either way, the website's **Device** page then shows *Radio bridge* with its name, and the radio.

## 8. Moving an existing install into the cluster

Your messages, contacts, channels, routes, battery history and users can come along.

1. **Update the old install to the release you'll run in the cluster**, and start it once: its users move into its
   database (`meshcore.db`).
2. **Stop its API** (the service `meshcore-api`, or the program).
3. With the example MySQL **running and the app not yet deployed** (section 5), forward MySQL to that computer:

   ```bash
   kubectl -n meshcore port-forward svc/meshcore-mysql 3307:3306
   ```

4. In another terminal on the old install's computer, in its `api` folder (as the user the API runs as):

   ```bash
   ./MeshCore.Api migrate-database --to MySql --connection "Server=127.0.0.1;Port=3307;Database=meshcore;User=meshcore" --password-stdin
   ```

   Give the database `password` from section 4 on the first line. It copies everything and checks the copy row by row;
   the old database isn't changed, so it stays your way back. (Windows: `.\MeshCore.Api.exe`.)
5. Deploy the app (section 5) and sign in with your old accounts.
6. Point the bridge at the cluster (section 7). If the old install used a bridge, it's the same bridge with a new
   address and password; if the radio was on the old computer itself, install the bridge there.

**What doesn't move:** the sign-in keys. They're tied to the old computer and can't be read anywhere else. So
everyone signs in again once, and apps or scripts with saved tokens need new ones. Nothing else is lost.

## 9. Running it

**Upgrades:** change `targetRevision` in both Applications to the new release tag and commit. Argo CD syncs; the old
API pod stops before the new one starts, and the new API upgrades the database when it starts. Read the release notes
first.

**Logs:**

```bash
kubectl -n meshcore logs statefulset/meshcore-api
kubectl -n meshcore logs deployment/meshcore-web
```

Every line has an ISO 8601 time. Security events (sign-ins, refused setup codes, password changes) are marked `AUDIT`,
so a log collector can keep them apart.

**The self-check** (native libraries, settings, the database, without changing anything):

```bash
kubectl -n meshcore exec meshcore-api-0 -- /app/MeshCore.Api --self-check
```

**Backups** (the example MySQL, as its root user; for your own server, back it up as you do):

```bash
kubectl -n meshcore exec meshcore-mysql-0 -- sh -c 'mysqldump --single-transaction -h 127.0.0.1 -uroot -p"$MYSQL_ROOT_PASSWORD" meshcore' > meshcore-backup.sql
```

Restore into an empty `meshcore` database, with the app stopped:

```bash
kubectl -n meshcore exec -i meshcore-mysql-0 -- sh -c 'mysql -h 127.0.0.1 -umeshcore -p"$MYSQL_PASSWORD" meshcore' < meshcore-backup.sql
```

*(CI restores into a scratch database, not over the live one.)*

**Encrypting the sign-in keys in the database (optional):** they're stored as they are, readable by whoever can read
the database. To encrypt them with a certificate, make a TLS Secret and turn on the component:

```bash
kubectl -n meshcore create secret tls meshcore-key-certificate --cert key.crt --key key.key
```

and in `application.yaml` under `source.kustomize`: `components: [components/key-certificate]`. Keep that certificate
safe: without it the stored keys can't be read, and everyone signs in again. *(CI checks that the component builds and
is accepted by the cluster, not a run with it.)*

### When a pod doesn't start

| You see | Check |
|---|---|
| `CreateContainerConfigError` | A Secret or one of its keys is missing: `kubectl -n meshcore describe pod <pod>` names it. Section 4. |
| The API's log: "Still can't reach the database …" | MySQL isn't up yet, or the connection string, password or user is wrong. The API keeps trying (every minute, after 15 minutes every 5 minutes); its REST API answers 503 until then. The same when MySQL goes away later ("Lost the database …"): the pod stays up and carries on once MySQL is back. |
| The API's log: "No users yet, and setup is closed" | No `setup-code` in `meshcore-passwords`: add it (section 4) and restart the API. |
| The website's setup page: "Setup is closed" | The same. |
| The website shows errors instead of pages | Its log: the API refused the website password (restart both after changing `website-password`), or it can't connect (the NetworkPolicy, `Web__ApiBaseUrl`). |
| Pods rejected: "violates PodSecurity" | Something added a container that doesn't meet the namespace's "restricted" rules. |
| The Device page: "Not linked" | The bridge: its log, `MeshCore.Bridge --status`, and [Bridge problems](SETUP.md#bridge-problems). Through an ingress other than ingress-nginx, check that it passes WebSockets on `/bridge/v1/link`. |
| `CrashLoopBackOff`, the log: "Container mode with SQLite, but the data folder … can't be written" | `Database__Provider` isn't `MySql`: SQLite needs a disk, which the example files don't give. |
