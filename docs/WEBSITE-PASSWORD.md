# Connect the website to the API: the website password (v2.0)

> Applies from v2.0. The design is in [SPLIT-PLAN.md §4](SPLIT-PLAN.md#4-security-design-for-the-internal-link); tasks
> S-11 to S-15 in [SPLIT-TASKS.md](SPLIT-TASKS.md) built it, and S-20 made the service installers set it up. Two
> computers, step by step: [SETUP.md](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere) (S-22).

`MeshCore.Web` (the website) talks to `MeshCore.Api` (the program with the radio) on port 5082. The API answers there
only to a request that carries the **website password**. Both programs keep the password in their own
`appsettings.json`, **encrypted**, so the file alone gives nothing away.

The password is generated for you: 43 random characters (256 bits). You never have to choose or remember it.

## On one computer: nothing to do

`start-platform.ps1` sets it up the first time it runs. It makes a password and hands it straight from the API to the
website. The password is never shown, never on a command line, and never written unencrypted to disk.

```powershell
.\start-platform.ps1
```

The first run says:

```
==> Setting up the website password (API: Api:Website:Password: not set.; website: Web:Api:Password: not set.)
    Done: both programs have it, encrypted. It isn't shown anywhere.
```

That's all. On every start the script asks both programs (`--status`) whether they have a password they can use, and
sets up a new one for both if either hasn't. That also covers switching between `-Simulator` and a radio: the
simulator keeps its data, and so its keys, in `data-sim`, so the API can't read a password encrypted with the other
folder's keys. The script then makes a new one; you don't have to do anything.

To change it (for example if you think it leaked), add `-NewWebsitePassword`. Both sides get a new one, and the
programs start with it:

```powershell
.\start-platform.ps1 -NewWebsitePassword
```

## By hand, on one computer

Use this if you start the programs yourself rather than with `start-platform.ps1`. Stop both programs first. In the
release folder, one line does both sides without showing the password:

```powershell
.\api\MeshCore.Api.exe website-password --quiet | .\web\MeshCore.Web.exe api-password --stdin
```

Then start both again. From source, build first, so no build messages get into the pipe:

```powershell
dotnet build MeshCore.slnx
```

```powershell
dotnet run --no-build --project src/MeshCore.Api -- website-password --quiet | dotnet run --no-build --project src/MeshCore.Web -- api-password --stdin
```

## By hand, step by step (or on two computers)

**1. On the API's computer**, make the password:

```powershell
.\api\MeshCore.Api.exe website-password
```

It prints something like this (with its own random password), once:

```
Website password (give this to MeshCore.Web, it isn't shown again):

    Jq3vN0x7cR2kP9wT5yB1mH8sL4dF6gA0zX2eC7uV9iK

Saved encrypted in api\appsettings.json (Api:Website:Password).
Next: on the website's computer, run  MeshCore.Web.exe api-password  and paste it.
```

**2. On the website's computer**, give it the password:

```powershell
.\web\MeshCore.Web.exe api-password --check
```

It asks for the password; paste it (nothing shows while you type) and press Enter. If the API refuses it, the command
says why and exits with code 2. It saves it encrypted in
`web\appsettings.json` (`Web:Api:Password`). With `--check` it then asks the API whether it's right:

```
Saved encrypted in web\appsettings.json (Web:Api:Password).
Checking with the API at http://127.0.0.1:5082 ... accepted.
```

**3.** Start (or restart) both programs.

On two computers, carry the password over by typing or pasting it into that prompt, for example through a remote
desktop session. Don't send it by mail or chat.

## Two computers: HTTPS and the certificate thumbprint

Over the network the link must use HTTPS, or the password would cross it readably. Both programs refuse to start
otherwise: the API when `Kestrel:Endpoints:Internal:Url` listens beyond `127.0.0.1` over `http://`, the website when
`Web:ApiBaseUrl` is `http://` to another computer.

**On the API's computer**, in `api\appsettings.json`:

```json
"Kestrel": { "Endpoints": { "Internal": { "Url": "https://0.0.0.0:5082" } } },
"Api": { "Internal": { "HostNames": [ "192.168.1.20", "api.home.lan" ] } }
```

The API then makes its own certificate for that endpoint, in `data\internal-https`, valid ten years. It is separate
from the website's certificate that phones trust. `HostNames` (optional) are the names and addresses it carries. Its
SHA-256 thumbprint is printed by `website-password` with the password, logged when the API starts, and shown on its own
with:

```powershell
.\api\MeshCore.Api.exe website-password --thumbprint
```

**On the website's computer**, give it both, with the API's address in `Web:ApiBaseUrl` (for example
`https://192.168.1.20:5082`):

```powershell
.\web\MeshCore.Web.exe api-password --thumbprint <the thumbprint> --check
```

It stores the thumbprint in `Web:Api:CertificateThumbprint` (not a secret; colons and lower case are fine). The website
then accepts that one certificate and no other, whoever signed it, for pages and live updates alike. Nothing turns
certificate checking off, in Development neither. If the API answers with another certificate, the website sends it
nothing and its pages say "The API's certificate doesn't match", with both thumbprints. A new certificate, and so a new
thumbprint, comes only if you change `HostNames` or the endpoint's address, or after ten years.

Allow port 5082 in the API computer's firewall from the website computer's address only. The full step-by-step guide,
with the Windows and Linux services: [SETUP.md, "Two computers"](SETUP.md#two-computers-the-api-with-the-radio-the-website-elsewhere).

## What ends up in the files

After setup, the two settings files look like this (shortened):

`api\appsettings.json`

```json
"Api": {
  "Website": {
    "Username": "website",
    "Password": "enc:v1:CfDJ8N3kX…"
  }
}
```

`web\appsettings.json`

```json
"Web": {
  "ApiBaseUrl": "http://127.0.0.1:5082",
  "Api": {
    "Username": "website",
    "Password": "enc:v1:CfDJ8Ha91…"
  }
}
```

- The two `enc:v1:` strings differ, although they hold the same password: each program encrypts with its own keys.
- Each can be decrypted only by **that program, on that computer, as that Windows user**. The keys are in the
  program's `data\keys` folder, protected by Windows (DPAPI).
- `Username` isn't a secret. Change it only if you like, and then the same on both sides.
- **From source**, the commands write to `appsettings.Local.json` instead (next to `appsettings.json`, ignored by git),
  so the password never ends up in a commit.

### Prefer to paste it in yourself?

You can also put the password **unencrypted** into either file, in place of the `enc:v1:` value:

```json
"Password": "Jq3vN0x7cR2kP9wT5yB1mH8sL4dF6gA0zX2eC7uV9iK"
```

The next time that program starts, it encrypts the value in the file and says so in its log:
`Encrypted Web:Api:Password in appsettings.json`. A password you make up yourself must be at least 32 characters.
Generating one is better.

## When something is wrong

| You see | What it means, and what to do |
|---|---|
| Website: "The website password isn't set up" | The website, or the API, has no password; the page says which. Run the setup above, then restart both. |
| Website: "The API refused the website password" | The two sides don't match, often after a new password on one side only. Run the setup again (both sides), then restart both. After a refusal the website asks the API again at most once a minute, so a page left open doesn't get its own address blocked. |
| API log: "No website password: the website can't connect" | The API has no password. Same fix. |
| "Can't decrypt Api:Website:Password" (or `Web:Api:Password`) | The file was copied from another computer or Windows user, or the `data\keys` folder was deleted. An encrypted value can't be moved. Make a new password (setup above). |
| API: "Too many wrong website passwords from 192.168.1.50" | Something kept trying wrong passwords. That address is blocked for 5 minutes. If it's your own website, fix its password. |
| "The API's certificate doesn't match" | `Web:Api:CertificateThumbprint` isn't the API's. Compare with `MeshCore.Api website-password --thumbprint` on the API's computer. If they differ, give the website the right one; if the API's own is the one shown as "expected", something else answers at `Web:ApiBaseUrl`. |
| API won't start: "listens on the network over plain HTTP" | Use `https://` for `Kestrel:Endpoints:Internal:Url`, or `127.0.0.1` when the website runs on the same computer. |
| Running as services | Let the installer do it: `install-windows-service.ps1 -NewWebsitePassword`, the `.deb`'s `configure-services.sh new-website-password`, or `install-macos-service.sh --new-website-password` ([install guides](install-windows.md)). Doing it by hand: run the commands **as each service's account**, since a value encrypted by your own user can't be read by the service. |

## How safe is it

- Anything that wants to use the API through port 5082 needs the website password, **and** for anything personal a
  signed-in user as well. A user's token taken from the website doesn't work on the scripts' port 5081, and the
  reverse.
- On one computer the API's port 5082 listens only on `127.0.0.1`, so other devices can't reach it at all.
- On two computers the link must use HTTPS, and the website accepts only the API's own certificate, so the password
  never crosses the network readably.
- Guessing is cut off: 5 wrong passwords from one address within a minute block it for 5 minutes. With 256 random bits,
  guessing can't succeed anyway.
- The password never appears in logs. The API keeps an **audit log** in `data\logs\audit-YYYYMMDD.log` (90 days):
  refused website passwords, blocked addresses, refused tokens, sign-ins and failed sign-ins, new website passwords,
  and user and password changes. Never a password or token.
- **Linux and macOS:** there's no DPAPI. The keys are a file only the program's user can read, so the encryption keeps
  the password out of `appsettings.json`, but someone who can log in as that user can decrypt it.
