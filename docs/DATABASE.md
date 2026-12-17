# The database: SQLite or MySQL

The API keeps the messages, contacts, channels, routes and battery history in a database. **SQLite is the default**:
one file, `meshcore.db` in the API's data folder, nothing to set up. From version 2.3 the API can use **MySQL** instead.
The website has no database of its own.

How it was built and tested: [DATABASE-PLAN.md](DATABASE-PLAN.md).

- [Which one?](#which-one)
- [Make the MySQL database](#make-the-mysql-database)
- [Move your data](#move-your-data) (console, Linux service, Windows service)
- [Check that it worked](#check-that-it-worked)
- [Settings](#settings)
- [Back up](#back-up)
- [Go back to SQLite](#go-back-to-sqlite)
- [Problems](#problems)

## Which one?

| | SQLite (default) | MySQL |
|---|---|---|
| Set up | Nothing | A database and a user on a MySQL server |
| Where the data is | `meshcore.db` in the API's data folder | On the MySQL server |
| Back up | Copy the data folder (API stopped) | `mysqldump`, plus the data folder |
| Good for | One install, a Raspberry Pi, most people | You already run MySQL and back it up; containers and clusters, where the database lives apart from the API |

- **Versions:** MySQL 8.0 and 8.4 LTS (tested on 8.4). MariaDB isn't supported (the provider is Oracle's, which doesn't
  support it), and neither is MySQL 5.7.
- **The users are in the database** since 2.4, so they move to MySQL with the rest. So are the encryption keys behind
  sign-ins, the API's and the website's. They are **not** copied by `migrate-database`: on Windows they only work for
  the account that made them, so the API makes new ones on the new database and everyone signs in once. The `keys/`
  folder in the API's data folder stays: it encrypts the passwords in the settings files, this database's among them,
  which are needed before the database can be reached. Keep backing up the data folder.
- **Both behave the same**: text is stored as `utf8mb4` (emoji included) and compared byte for byte, as in SQLite. The
  whole test suite runs on both in CI.

## Make the MySQL database

On the MySQL server, as an administrator (`mysql -u root -p`):

```sql
CREATE DATABASE meshcore CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
CREATE USER 'meshcore'@'192.168.1.%' IDENTIFIED BY 'a long password of its own';
GRANT ALL PRIVILEGES ON meshcore.* TO 'meshcore'@'192.168.1.%';
```

- **`'192.168.1.%'`** is where the API connects from: use its address, `'localhost'` when MySQL runs on the same
  computer, or `'%'` for anywhere.
- **The privileges are on this database only.** The API creates its tables and indexes, sets the database's character
  set, and, if you replace the database with `--force`, drops and creates it again.
- **Leave the database empty.** The API (or the move below) creates the tables. If the database doesn't exist yet, the
  API creates it, but then the user needs the right to create databases.
- **The server must accept connections from the API's computer.** A MySQL in a container or on another computer often
  listens only on `127.0.0.1` until you change its `bind-address`.

## Move your data

`migrate-database` copies everything from the database the API uses to another one, then checks the copy row by row.
It works both ways: SQLite to MySQL and MySQL back to SQLite.

- **The API must be stopped.** A SQLite source is locked for the whole copy, so a running API is refused.
- **Your data is never changed.** The old database stays as it was: it's your way back.
- **The target must be empty** (no tables, or only an empty schema). `--force` replaces a non-empty one, after asking;
  give it twice not to be asked. A replaced SQLite file is kept, renamed `meshcore.db.before-copy-<time>`; a replaced
  MySQL database is dropped.
- **It copies the messages, contacts, channels, routes, read markers and battery history**, with their IDs, in
  batches of 1,000 with progress. It then compares the row count, the highest ID and a checksum over every value for each
  table. Any difference stops it with exit code 1 and leaves the target as it is.
- **Passwords come from standard input**, never the command line: `--password-stdin` for the target,
  `--from-password-stdin` for a MySQL source.

Pick the way your API runs.

### Started from the console (start-platform)

Stop both programs (Ctrl+C), then in the API's folder (`api` in the release folder):

```powershell
.\MeshCore.Api.exe migrate-database --to MySql --connection "Server=db;Database=meshcore;User=meshcore" --password-stdin --switch
```

On Linux and macOS it's `./MeshCore.Api` with the same options. Type the password and press Enter; it isn't hidden
here, so make sure nobody looks over your shoulder (or pipe it in from a password manager).

`--switch` points the API's `appsettings.json` at the copy, with the password encrypted with this account's keys. Then
start the programs as usual. Without `--switch` the API keeps using the old database (it says "Not switched" and prints
the three settings to set yourself).

### The Linux service (.deb or .tar.gz)

```sh
sudo /opt/meshcore-computer-client/configure-services.sh migrate-database --to MySql \
    --connection "Server=db;Database=meshcore;User=meshcore" --password-stdin
```

- It asks for the password (hidden), stops `meshcore-api`, runs the copy as the `meshcore-api` user, and starts the
  service again.
- The settings go to `/etc/meshcore-computer-client/api/appsettings.Local.json`, with the password encrypted with the
  service's own keys.
- If the copy doesn't finish, the service starts again on its old database.

### The Windows services

In PowerShell as Administrator, in the unpacked release folder:

```powershell
.\service\install-windows-service.ps1 -MigrateDatabase MySql -DatabaseConnection "Server=db;Database=meshcore;User=meshcore"
```

- It asks for the password (hidden), stops the services, copies and checks, and writes the settings to the API's
  `appsettings.json`.
- Then it starts the services again and waits until `meshcore-api` has encrypted the password with its own keys. Until
  then the file is readable only by Administrators, SYSTEM and the service.
- Moving away from MySQL later, it also asks for the current database's password: the service's encrypted copy can't
  be read by Administrator. `-ReplaceDatabase` replaces a target that isn't empty.

### All the options

| Option | |
|---|---|
| `--to <Sqlite\|MySql>` | The database to copy to |
| `--connection "…"` | Its connection string, without the password. SQLite: `"Data Source=<file>"`; left out, `meshcore.db` in the data folder |
| `--password-stdin` | Read the target's password from the first line of standard input |
| `--from <Sqlite\|MySql>`, `--from-connection "…"` | Copy from another database than the API's own |
| `--from-password-stdin` | Read the source's password from the next line of standard input |
| `--dry-run` | Check both sides and count the rows; copy nothing |
| `--force` | Replace a target that isn't empty (asks first; twice: doesn't ask) |
| `--switch` | Point the API at the target afterwards, the password encrypted with this account's keys: run it as the account the API runs as |
| `--settings <file>` | The settings file `--switch` changes (default: the program's `appsettings.json`) |

Exit codes: **0** copied and checked, **1** failed (the message says why), **2** wrong use, **5** the target isn't
empty (see `--force`). `MeshCore.Api migrate-database --help` shows the same list.

## Check that it worked

1. **The copy's last lines** say `Checked: every table has the same rows, highest IDs and values (… rows).` The
   `logs/audit-*.log` in the API's data folder records each copy.
2. **The API's log, on start:** `Database: MySQL 8.4.3 (db:3306, database meshcore, user meshcore), up to date`.
3. **The website:** an Admin sees the database on the **Device** page, in the Connection card.
4. **The self-check** looks at the configured database without changing anything. Run it as the account the API runs
   as, which can decrypt the password:

   ```sh
   ./MeshCore.Api --self-check                         # console install, in the api folder
   sudo sh -c 'cd /etc/meshcore-computer-client/api && runuser -u meshcore-api -- env HOME=/var/lib/meshcore-computer-client/api \
       DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/meshcore-computer-client/api/.net /opt/meshcore-computer-client/api/MeshCore.Api \
       --self-check --MeshCore:DataDirectory=/var/lib/meshcore-computer-client/api'   # the Linux service
   ```

   It prints `Database: MySQL 8.4.3 (…): reached, up to date` and exits 0, or says what's wrong and exits 1.
5. **New messages** show up in the website as before, and in MySQL:
   `SELECT COUNT(*) FROM meshcore.Messages;` grows.

## Settings

In the API's settings (`appsettings.json`, or `appsettings.Local.json` with the Linux service), section `Database`:

```jsonc
"Database": {
  "Provider": "MySql",                                           // "Sqlite" (the default) or "MySql"
  "ConnectionString": "Server=db;Database=meshcore;User=meshcore", // without the password
  "Password": "enc:v1:…"                                         // encrypted; SQLite has none
}
```

- **`ConnectionString`** takes the provider's usual options: `Port=3306` (the default), `SslMode=Required` to insist
  on TLS. For SQLite, empty means `meshcore.db` in the data folder; the older `ConnectionStrings:Mesh` still works.
- **A password inside the connection string is refused**: put it in `Database:Password`, which is kept encrypted.
- **A plain `Password`** is encrypted in place when the API starts (`enc:v1:…`), with the keys of the account that runs
  it. The Linux service can't write its settings, so there use `migrate-database --switch` as the service's user, which
  is what `configure-services.sh migrate-database` does.
- **Containers and clusters:** environment variables work too, `Database__Provider`, `Database__ConnectionString` and
  `Database__Password` (for example from a Kubernetes Secret). A password from the environment is used as it is.
- **Starting with MySQL on a new install** is easiest with the move above: start the API once on SQLite, then move
  the (nearly empty) data. Or set the three settings yourself and start the API: it creates the tables.
- **If MySQL can't be reached**, the API starts anyway, logs why and keeps trying (after 2, 5, 10, 30 seconds, then every
  minute; after 15 minutes, every 5 minutes). Until then the REST API answers 503, `/healthz` shows
  `"database":"Unavailable"`, and the radio waits.
- **If MySQL goes away while the API runs** (the server restarts, the network or a firewall drops the connection), the
  API keeps running. The log says "Lost the database, MySQL (…)", and the API tries again every minute for 15 minutes,
  then every 5 minutes, until MySQL answers ("The database is back … after 12 min"). Meanwhile the REST API answers
  503 (the website can't show or send anything). The API stays connected to the radio but takes no messages off it:
  the radio keeps the messages it receives queued, and they're fetched and stored once the database is back, along
  with any changes to contacts and channels. Nothing needs restarting.
- **No incoming message or delivery tick is lost.** Messages are taken off the radio only while the database is
  available, one at a time, each stored before the next. If the database goes away just as one has been taken (before
  the API has noticed), that one is written to the `unsaved-messages` folder in the API's data folder and stored first
  when the database is back, also after a restart. Delivery ticks (✓✓) for messages you sent before the outage are kept
  the same way, since the radio sends them only once, and recorded when the database is back. Not kept: the route map
  of messages that arrive during an outage.

## Back up

Stop nothing for MySQL; back up both:

1. **The database**, with `mysqldump` on a computer that can reach it:

   ```sh
   mysqldump --single-transaction --default-character-set=utf8mb4 -h db -u meshcore -p meshcore > meshcore-2026-12-14.sql
   ```

   To restore: make an empty database as above, then `mysql -h db -u meshcore -p meshcore < meshcore-2026-12-14.sql`.
2. **The API's data folder**: the keys (which decrypt `Database:Password`, the website password and the users'
   sign-in key) and the certificates. See [SETUP.md](SETUP.md#back-up-and-move).

A SQLite copy is a backup too, readable without MySQL: stop the API, then
`MeshCore.Api migrate-database --to Sqlite --connection "Data Source=backup-2026-12-14.db"` (no `--switch`).

## Go back to SQLite

Two ways:

- **With everything since the move:** copy MySQL back, as above, with `--to Sqlite`.
  - Console: `MeshCore.Api migrate-database --to Sqlite --force --switch`.
  - Linux service: `sudo /opt/meshcore-computer-client/configure-services.sh migrate-database --to Sqlite --force --force`.
  - Windows services: `.\service\install-windows-service.ps1 -MigrateDatabase Sqlite -ReplaceDatabase` (asks for the MySQL password).

  The old `meshcore.db` from before the move is kept, renamed `meshcore.db.before-copy-<time>`.
- **Back to where you were before the move:** set `Database:Provider` to `Sqlite` and empty `ConnectionString` and
  `Password`, then restart the API. The old `meshcore.db` was never changed, but it doesn't have what arrived while
  the API used MySQL.

## Problems

| What you see | What to do |
|---|---|
| The log says "Can't reach the database, MySQL (…)", the REST API answers 503, `/healthz` shows `"database":"Unavailable"` | MySQL is down, or the address, user or password is wrong, or the user may not connect from this computer (`'meshcore'@'<address>'`). The log line has MySQL's own reason; the API keeps trying. |
| The log says "Lost the database, MySQL (…)" and then "Still can't reach the database" every few minutes | The API was using MySQL and lost it. It carries on by itself once MySQL answers again; check the MySQL server and the network between them. |
| "no connection to <server>:3306: nothing answered there, or the connection was refused" (the log, `migrate-database` or the self-check) | The API never reached MySQL. Check that MySQL runs there; that no firewall blocks TCP port 3306 from the API's computer (the server's own, and one in front of it, such as a hosting provider's); and that MySQL listens on the network, not only on `127.0.0.1` (`bind-address`). On Windows, `Test-NetConnection <server> -Port 3306` must say `TcpTestSucceeded : True`. |
| After a copy, the Device page still shows SQLite | The copy ran without `--switch`, so the API's settings weren't changed (the copy's last lines say "Not switched"). Stop the API and copy again with `--force --switch`: that also brings what arrived since. |
| "Database:ConnectionString has a password in it" | Take `Password=…` out of the connection string and put it in `Database:Password`. |
| "Can't decrypt Database:Password" | It was encrypted by another account or computer. Set it again as plain text (or move again with `--switch`); it's encrypted on the next start. |
| "Database:Password is unencrypted in …, and it couldn't be encrypted there" (Linux service) | The service can't write its settings. Run the move with `configure-services.sh migrate-database` instead. |
| `migrate-database`: "… is in use. Stop the API first" | The API (or another program) still has `meshcore.db` open. Stop it and run the copy again. |
| `migrate-database`: "… isn't empty", exit 5 | The target already has data. Use another database, or replace it with `--force`. |
| `migrate-database`: "… isn't up to date" | The source was made by an older version: start this version of the API on it once, stop it, then copy. |
| `migrate-database`: "… values differ (checksum)", exit 1 | The copy doesn't match; the target is left for you to look at. Report it as a bug; your source is unchanged. |
| The self-check says "used by a newer version of MeshCore" | A newer version has changed this database. Use that version, or restore a backup from before it. |
| Copying fails with "Data too long" | A value is longer than the model allows. Report it as a bug, with the table's name. |
