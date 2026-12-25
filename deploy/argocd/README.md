# MeshCore Computer Client with Argo CD

Example files for running MeshCore Computer Client in a Kubernetes cluster with Argo CD. The manifests are in
[`deploy/kubernetes`](../kubernetes) (Kustomize); these two Applications point Argo CD at them.

| File | What it is |
|---|---|
| `application.yaml` | The app: the API (one replica), the website, the ingress and the network rules |
| `application-mysql.yaml` | Optional: a MySQL 8.4 with a volume, for a cluster without a database server |

## 1. The Secrets (once, by hand)

Passwords are never kept in Git, and Argo CD leaves these Secrets alone. Make each password long and random, for
example with `openssl rand -base64 32`, and keep a copy in your password manager.

```bash
kubectl create namespace meshcore

# The database: "password" for the meshcore user (the API uses it too); "root-password" only for the optional MySQL.
kubectl -n meshcore create secret generic meshcore-database \
  --from-literal=password='<database password>' \
  --from-literal=root-password='<MySQL root password>'

# The website password (the website and the API both get it), the radio bridge's password, and the one-time code for
# creating the first Admin account on the website.
kubectl -n meshcore create secret generic meshcore-passwords \
  --from-literal=website-password='<at least 32 characters>' \
  --from-literal=bridge-password='<at least 32 characters>' \
  --from-literal=setup-code='<a code you type once>'
```

The ingress's certificate goes in the Secret `meshcore-tls`: let cert-manager make it (uncomment the annotation in
`deploy/kubernetes/ingress.yaml` and name your ClusterIssuer), or make it yourself with `kubectl create secret tls`.

## 2. Copy and change the Applications

Copy both files to the Git repository that holds your Argo CD Applications, and change:

- `targetRevision`: the release tag to run, the newest on the Releases page (for example `v2.5.1`). The manifests at that tag name that release's images.
- The host name (twice) in `application.yaml`'s patch: the name the ingress answers on, the one in the certificate.
- Without the optional MySQL: leave out `application-mysql.yaml` and point `Database__ConnectionString` at your server
  (in a copy of `deploy/kubernetes/config.yaml`, or another patch in the Application).
- If your ingress controller isn't ingress-nginx in the namespace `ingress-nginx`, change the namespace in
  `deploy/kubernetes/networkpolicy.yaml` (and the `nginx.ingress.kubernetes.io` annotations are then ignored).

Then apply them once; Argo CD keeps them in step from then on:

```bash
kubectl apply -n argocd -f application-mysql.yaml -f application.yaml
```

## 3. First start

1. Wait until both pods are ready: `kubectl -n meshcore get pods`.
2. Open `https://<your host name>/`, give the setup code from the Secret, and create the first Admin account.
3. Remove the setup code once you have the account (it's only needed while there are no users):
   `kubectl -n meshcore patch secret meshcore-passwords --type json -p '[{"op":"remove","path":"/data/setup-code"}]'`
4. Link a radio: on the computer next to the radio, set up the radio bridge with
   `Bridge:ApiUrl` = `wss://<your host name>/bridge/v1/link` and no thumbprint (docs/SETUP.md, "An API in a Kubernetes
   cluster").

## Upgrades

Change `targetRevision` in both Applications to the new release tag. The API is a StatefulSet with one replica, so the
old pod stops before the new one starts (the radio link can only be held once); the database is upgraded by the new
API when it starts.

## Optional: encrypt the sign-in keys with a certificate

The sign-in keys are stored in the database. To encrypt them there, make a TLS Secret `meshcore-key-certificate` and
add `components: [components/key-certificate]` to `deploy/kubernetes/kustomization.yaml` (in your copy, or with
`kustomize.components` in the Application). Keep that certificate: without it, the stored keys can't be read and
everyone signs in again.
