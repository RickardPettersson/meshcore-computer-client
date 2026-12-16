# Plan: SQLite or MySQL, chosen in the settings (Phase 12)

*Written 2026-12-12 · Status: agreed (§8), D-01 to D-09 done (D-08 by the owner, 2026-12-16), D-10 later · Order: route map (10) → radio bridge (11) → **database (12)** →
Kubernetes (13)*

**Goal:** the API stores its data in **SQLite** (the default, as today) or **MySQL**, chosen in `appsettings.json`.
It's built so that a third database, **SQL Server**, is mostly a package and a set of migrations later. A command
copies an existing SQLite database to MySQL (and back), with a step-by-step guide. This comes before Kubernetes,
where a MySQL server is easier to run and back up than a SQLite file on a volume.

## 1. Where we are

The data layer is already clean EF Core:
- **`MeshCore.Data`** has `MeshDbContext` (5 tables: Contacts, Channels, Messages, ReadMarkers, BatteryReadings),
  `MeshStore` and 5 migrations.
- **Dates** are stored as Unix milliseconds (a value converter), so they sort and compare the same on every database.
- **No raw SQL, no explicit transactions.** Queries use LINQ, `ExecuteUpdate` and `ExecuteDelete` only.
- **Public keys are stored in lowercase**, and code lowercases input before comparing.

What's tied to SQLite:

| Where | What |
|---|---|
| `ApiServer.cs` | `UseSqlite(connectionString)` from `ConnectionStrings:Mesh` or `data/meshcore.db` |
| `MeshDbContext.cs` | the design-time factory (`UseSqlite`) for `dotnet ef` |
| `Migrations/` | generated for SQLite. **EF migrations are per database type**: MySQL needs its own set. |
| `Import1x.cs`, `SelfCheck.cs` | SQLite directly: the 1.x database *is* SQLite (unchanged), and the self-check loads the native library |
| tests | an in-memory SQLite database with the real migrations (`TestDb`) |

The users (`appsettings.auth.json`) and the encryption keys are files, not in the database (see §8, question 3).

## 2. Choosing the database

```jsonc
// api/appsettings.json
"Database": {
  "Provider": "Sqlite",              // "Sqlite" (default) or "MySql"; later "SqlServer"
  "ConnectionString": null,          // SQLite: null = data/meshcore.db. MySQL: "Server=db;Port=3306;Database=meshcore;User=meshcore"
  "Password": null                   // MySQL's password, kept apart from the connection string and encrypted (enc:v1:)
}
```

- **Default is SQLite**, with the same file as today, so existing installs change nothing.
- **`ConnectionStrings:Mesh`** (today's setting) still works as the SQLite connection string.
- **`Database:Password`** is a secret: like the website password it's encrypted in place on the first start
  (`enc:v1:`), and on Kubernetes it can come from a Secret (an environment variable). A password written inside
  `ConnectionString` is refused at start, with a message to use `Database:Password` instead, so it can't stay
  readable.
- **An unknown provider, or a database that can't be reached:** the API says so clearly ("can't reach MySQL at db:3306:
  …") and keeps retrying with a backoff, because in a cluster the database may start after the API. `/healthz` reports
  `database: unavailable` meanwhile.
- **Migrations run on start** for both, as today.

## 3. The design: one model, one migrations project per database

This is the layout Microsoft recommends for several providers (*migrations in separate assemblies*):

```
src/MeshCore.Data/            MeshDbContext, entities, MeshStore: no provider package at all
src/MeshCore.Data.Sqlite/     UseSqlite + the SQLite migrations (today's 5, moved unchanged)
src/MeshCore.Data.MySql/      UseMySQL + the MySQL migrations (one Initial migration with today's whole schema)
(later) MeshCore.Data.SqlServer/
```

- **`MeshDbContext` stays one class.** Each provider project registers it with `MigrationsAssembly(...)` pointing at
  itself, and has its own design-time factory.
- **Existing SQLite databases keep working.** The 5 migrations move with their IDs unchanged, and EF matches them by
  ID in `__EFMigrationsHistory`.
- **One command adds a migration everywhere:** `build/add-migration.ps1 <Name>` runs `dotnet ef migrations add` for
  each provider. A CI test fails if any provider's migrations are behind the model (`HasPendingModelChanges()`), so
  nobody can change the model for one database and forget the other.
- **A small `DatabaseSetup.Add(services, options)`** picks the provider project from `Database:Provider`. The API, the
  tests and the copy command all use it.

### MySQL specifics

- **Provider:** Oracle's **`MySql.EntityFrameworkCore`**. It's the one with an EF Core 10 release today (10.0.x).
  Pomelo, the more widely used provider, supports EF Core 9 and earlier; its EF Core 10 work is still open, and its
  README points EF Core 10 users to a fork. Check again when the task starts. Since only `MeshCore.Data.MySql`
  references the package, switching later means changing the package and generating the migrations again.
- **Versions:** MySQL 8.0 and 8.4 LTS. MariaDB isn't supported by Oracle's provider (§8, question 2).
- **Text:** `utf8mb4` (emoji in messages) with the binary collation `utf8mb4_bin`. SQLite compares text exactly, so
  this keeps the results identical, including the sorting of contact names.
- **IDs:** `Messages.Id` and `BatteryReadings.Id` are `AUTO_INCREMENT`. The copy keeps the IDs, because read markers
  point at message IDs.
- **Types:**
  - dates are `BIGINT` (Unix ms), as on SQLite;
  - `byte[]` becomes `VARBINARY`;
  - `uint` (ACK codes) becomes `INT UNSIGNED`;
  - `double` stays `DOUBLE`.
- **Transient failures:** connection retries with a backoff (EF's execution strategy). There are no explicit
  transactions to wrap.
- **Rights the MySQL user needs:** `CREATE, ALTER, DROP, INDEX, REFERENCES, SELECT, INSERT, UPDATE, DELETE` on its own
  database (for the migrations on start).

## 4. Copying SQLite to MySQL: `MeshCore.Api migrate-database`

```
MeshCore.Api migrate-database --to MySql [--connection "Server=db;Database=meshcore;User=meshcore"] [--password-stdin]
                              [--from Sqlite --from-connection "Data Source=…"] [--dry-run] [--force] [--switch]
```

1. **The API must be stopped.** For SQLite, the command takes the file exclusively and refuses if something holds it.
2. **The target must be empty** (no tables, or only an empty schema). `--force` drops and recreates it, after asking
   on the console unless `--force` is given twice.
3. **Creates the schema** by running the target's migrations, so the result is exactly what the API would make.
4. **Copies the tables** in a safe order (Channels, Contacts, Messages, ReadMarkers, BatteryReadings):
   - in batches of 1,000, with explicit IDs;
   - then sets each `AUTO_INCREMENT` past the highest ID;
   - with progress on the console (`Messages: 1,575 / 1,575`).
5. **Checks the copy:** row counts per table, the highest ID, and a checksum over every row's values, for both sides.
   Any difference stops it with exit code 1 and leaves the target for inspection.
6. **Never changes the source.** The SQLite file stays as the way back.
7. **`--switch`** then sets `Database:Provider`, `Database:ConnectionString` and `Database:Password` in the API's
   `appsettings.json`:
   - the password is written plain and encrypted by the API on its next start, the same way the service installers
     handle the website password;
   - without `--switch`, it prints the three settings to set.
8. **Works in every direction** (MySQL → SQLite too): useful as a backup, or to go back.

Exit codes as for `import-1x`: 0 copied and checked, 1 failed, 2 wrong use, 5 the target isn't empty.

**For the services:**
- **Linux:** `configure-services.sh migrate-database --to MySql …` stops `meshcore-api`, runs the copy as the
  `meshcore-api` user, and starts the service again.
- **Windows:** `install-windows-service.ps1 -MigrateDatabase MySql -DatabaseConnection "…"` does the same, and asks for
  the password hidden.

**The guide**, a new `docs/DATABASE.md`, covers:
- choosing a database;
- creating the MySQL database and user (the exact SQL, with `utf8mb4_bin`);
- the settings;
- the copy, step by step, and how to check it worked;
- backups with `mysqldump`;
- going back to SQLite.

## 5. Testing both

- **Every data and API test runs on SQLite**, in memory, as today, and **on MySQL too** when
  `MESHCORE_TEST_MYSQL` holds a connection string. Locally that's optional.
- **CI** gets a job with a **MySQL 8.4 service container** that runs the API tests and the migration tests against it.
- **A parity test** runs the same scripted workload on both, then compares every row and the results of every
  `MeshStore` query, including sort orders and date ranges.
- **Migration tests:**
  - SQLite → MySQL → SQLite gives identical rows;
  - a non-empty target is refused;
  - a broken copy is detected by the checksum;
  - read markers still point at the right messages.
- **A copy of the owner's real data** (in the scratchpad, deleted afterwards) is copied to a local MySQL and checked
  table by table.

## 6. Tasks

| # | Task | Done when |
|---|---|---|
| D-01 ✅ (`dee8ff6`) | `Database` settings and `DatabaseSetup`; `ConnectionStrings:Mesh` kept; `Database:Password` encrypted in place; a password inside the connection string refused; clear errors and retry when the database is down; `/healthz` shows the database state | The API starts as before on SQLite with no settings changed; an unknown provider and a refused connection give clear messages |
| D-02 ✅ (`e3ed7cf`) | Split into `MeshCore.Data` (provider-free), `MeshCore.Data.Sqlite` (today's migrations, IDs unchanged) and the design-time factories; `build/add-migration.ps1` | An existing 2.0 database (a copy of real data) starts with no migration applied; all tests pass |
| D-03 ✅ (`799fcfe`, no live run yet) | `MeshCore.Data.MySql`: the provider (check Pomelo's EF Core 10 status first), the Initial migration, `utf8mb4_bin`, retries | The API runs against MySQL 8.4 with the simulator: messages, contacts, battery, read markers |
| D-04 ✅ (`4158394`, `75ccc4f`) | Tests on both providers, and D-03's live check: `MESHCORE_TEST_MYSQL`, the CI MySQL job, the parity test, `HasPendingModelChanges` per provider | CI green with both; a model change with only one provider's migration fails CI |
| D-05 ✅ (`be60cd1`) | `migrate-database`: both directions, empty-target check, batches with IDs, `AUTO_INCREMENT`, verification, `--dry-run`, `--force`, `--switch` | The migration tests pass; a round trip SQLite → MySQL → SQLite is identical |
| D-06 ✅ (`f657042`) | `--self-check` checks the configured database; the Admin's Device page shows "Database: MySQL 8.4 at db" or "SQLite (file)" | Visible in the simulator; the self-check fails clearly without the database |
| D-07 ✅ (`f9738e6`) | Services: `configure-services.sh migrate-database`, Windows `-MigrateDatabase`; the password handed to the service account to encrypt | Install test in CI: the Linux service moved to the MySQL container and back |
| D-08 ✅ (the owner, by hand, 2026-12-16) | Hands-on: a copy of the owner's data moved to a local MySQL, the API run against it with the Heltec | Counts and checksums match; messages arrive and are stored in MySQL |
| D-09 ✅ (`8681eb9`) | Docs: `DATABASE.md`, SETUP settings, PLAN §2 and §7, STATUS | — |
| D-10 *(later)* | SQL Server: `MeshCore.Data.SqlServer`, `IDENTITY_INSERT` in the copy, `uint` mapped to `bigint` | Same tests as D-04 against SQL Server |

## 7. What changes in the Kubernetes step (Phase 13)

- The API uses MySQL (in the cluster or managed). Its password comes from a Kubernetes Secret.
- The database no longer needs a persistent volume. The users file and the encryption keys still do, unless they move
  into the database (§8, question 3).
- SQLite on a volume stays possible for a small install.

## 8. Decisions (agreed with the owner, 2026-12-12)

1. **MySQL provider:** Oracle's `MySql.EntityFrameworkCore`, since it supports EF Core 10 today. Pomelo's status is
   checked again when D-03 starts; switching means changing the package in `MeshCore.Data.MySql` and generating its
   migrations again.
2. **MariaDB** isn't supported in this phase (Oracle's provider doesn't support it). It can come later with Pomelo.
3. **Users and encryption keys stay files** in this phase. Moving them into the database is decided in the Kubernetes
   plan (Phase 13).
4. **A MySQL server for the hands-on test** (answered by D-08: the owner's own remote MySQL 8.0). This PC has neither Docker nor MySQL today (checked
   2026-12-12; WSL is installed). Options: install MySQL 8.4 for Windows, run it in WSL, or use another server on the
   network. CI covers everything else with its MySQL container.

## 9. Results

**D-01** (`dee8ff6`): the `Database` settings, and starting while the database is down.
- `DatabaseSettings` (in `MeshCore.Data`) reads `Database:Provider`, `Database:ConnectionString` and
  `Database:Password`. `Sqlite` is the default and, until D-03, the only provider: `MySql` is refused by name, like any
  other. `ConnectionStrings:Mesh` still works; both set to different databases is refused. A password inside either
  connection string is refused without being echoed, and so is a password for SQLite.
- `Database:Password` joins the website and bridge passwords in `UseEncryptedSettings`: encrypted in place on start.
- `DatabaseSetup.AddMeshDatabase` registers the context factory for the provider, the store and a `DatabaseState`.
- `DatabaseStartup` migrates on start. If that fails the API starts anyway, logs where and why (never the password)
  and retries after 2, 5, 10, 30 and then every 60 s. Meanwhile the REST API answers 503 with `Retry-After: 10` and
  no server or path in the answer, `/healthz` shows `"database":"Unavailable"`, and the radio, the battery log and
  the route retention wait.
- Tests: 12 (settings rules, retry until the database appears, the API's 503 and `/healthz` before and after) and 2
  in the security suite (a password in the connection string stops the start; a plain `Database:Password` is
  encrypted in the file). All 658 tests pass.
- Checked on a scratchpad copy of the owner's database (deleted afterwards): the API started with no settings
  changed, logged "SQLite (…), up to date", applied no migration (still 7) and left the 1,733 messages as they were.

**D-02** (`e3ed7cf`): one data model, one project per database.
- `MeshCore.Data` has the model, the store and the settings, and references only EF Core's relational package: no
  provider. A database is an `IMeshDatabase`: it checks its own settings, says where the data is, and configures the
  context with its own migrations assembly. The API lists the ones it supports in `MeshDatabases.All`.
- `MeshCore.Data.Sqlite` has `SqliteMeshDatabase`, `UseMeshSqlite` (SQLite with its migrations), the design-time
  factory and the 7 migrations, moved with their IDs unchanged (only the namespace changed).
- `build/add-migration.ps1 <Name>` adds the migration to every database project, each its own `dotnet ef` startup
  project, then checks none is behind the model; `-Check` only checks. The API no longer references EF Design.
- `DatabaseSettings.ToString()` prints the location, never the password. `ConnectionStrings:Mesh` is read for SQLite
  only.
- Tests: 4 new (the model project has no provider and no migrations; SQLite's migration IDs are unchanged, applied, and
  match the model; every provider in the enum has a database; the settings never print the password), and the website
  may not use `MeshCore.Data.Sqlite`. All 662 tests pass; CI #110 green.
- Checked on a scratchpad copy of the owner's 2.2 database (deleted afterwards): the API started, logged "up to date",
  applied no migration (still 7) and changed no counts (1,734 messages, 91 routes, 5,411 battery readings).

**D-03** (`799fcfe`): MySQL as a second database. **Not yet run against a live MySQL server** (none on the
development PC; the owner chose to skip it): that check moves to D-04's CI MySQL job.
- Provider: Oracle's `MySql.EntityFrameworkCore` 10.0.12. Checked again on 2026-12-14: Pomelo still has no EF Core 10
  release (its upgrade pull request is open, and its README points EF Core 10 users to the Microting fork).
- `MeshCore.Data.MySql`: `MySqlMeshDatabase`, `UseMeshMySql` (its own migrations; retries: 5 tries up to 10 s apart),
  the design-time factory, and one Initial migration with the whole schema: `AUTO_INCREMENT` IDs, `int unsigned` ACK
  codes, `bigint` dates, `longblob` paths.
- Oracle's provider ignores character sets and collations set in the model, so the Initial migration has one line added
  by hand: `ALTER DATABASE CHARACTER SET utf8mb4 COLLATE utf8mb4_bin`, before the tables, which take it as default.
  Its generated code also names a class without a `using` when the model has MySQL annotations; there are none now.
- Settings: `Database:Provider` `MySql` needs `Database:ConnectionString` with server, database and user, and never
  reads `ConnectionStrings:Mesh`. The password is added only when connecting (`PersistSecurityInfo` off); logs say
  "MySQL (server:port, database x, user y)".
- `build/add-migration.ps1` covers both databases; both match the model.
- Tests: 3 new (MySQL settings and refusals, the password kept out of every description and added when connecting,
  MySQL's migrations matching the model without a server); the website may not use `MeshCore.Data.MySql` or
  `MySql.Data`. All 665 tests pass; CI #112 green.

**D-04** (`4158394`, fixes `75ccc4f`): the API tests on MySQL too, and D-03's live check.
- `MESHCORE_TEST_MYSQL` holds a test server's connection string. When set, `TestDb` and the API test factory give each
  test its own database (`mcc_test_<guid>`), dropped afterwards; tests that choose their database keep it.
- CI's `mysql` job runs the API tests against a MySQL 8.4 service container. First run (CI #114): 254 of 257 passed,
  and the 3 failures were real:
  - **Heard nodes:** trimming to the newest 1000 used `DELETE … NOT IN (SELECT … LIMIT)`, which MySQL refuses. The keys
    to drop are now read first.
  - **Ties:** heard nodes heard at the same moment came back in different orders (found by the parity test). Ties now
    sort by key (heard nodes, contacts) or ID (battery readings).
  - **Stopping the API:** one test's stop failed with "Authentication to host failed" from a cancelled query. The test
    helper cleared every MySQL connection pool when it dropped a database; it now clears only its own. A MySQL test
    now checks that cancelling a running query doesn't throw from the cancel. It passed in CI #115, but one run doesn't
    rule out a rare race: if it comes back, it's the Oracle driver's cancel (a second connection that runs `KILL QUERY`).
- **Parity test:** the same work on SQLite and MySQL, then every row of every table and the result of every
  `MeshStore` query compared (contacts with case, accents and emoji, channels, messages, ACKs, routes, read markers,
  mutes, battery with pruning, heard nodes). Without MySQL it compares two SQLite runs.
- **A model change with only one database's migration fails the tests:** checked by adding a property to an entity
  without a migration; the SQLite and the MySQL model checks both failed (reverted).
- CI #115 green in every job, `mysql` included (258 API tests on MySQL 8.4). All 667 tests pass on SQLite.

**D-05** (`be60cd1`): `MeshCore.Api migrate-database`, copying the data between databases.
- As planned in section 4, in either direction. The source is the API's own database, or `--from` and
  `--from-connection`; passwords come from standard input (`--password-stdin`, `--from-password-stdin`), never the
  command line. `--settings` says which file `--switch` changes.
- The engine (`DatabaseCopy`, in `MeshCore.Data`) has no provider code. Each database adds its own part: how it's opened
  for the copy, how a non-empty target is replaced, and the next IDs.
  - **SQLite:** the source file is taken exclusively for the whole copy (`locking_mode = EXCLUSIVE`, an exclusive
    transaction rolled back at the end), so a running API is refused ("is in use. Stop the API first"). A replaced
    target's old file is kept, renamed `*.before-copy-<time>`.
  - **MySQL:** a replaced database is dropped and made again; `AUTO_INCREMENT` is set past the highest copied ID. There's
    no lock that shows a running API, so the usage says to stop it first.
- Copy order: Channels, Contacts, HeardNodes, Messages, MessageRoutes, ReadMarkers, BatteryReadings. Tables with an ID go
  in batches of 1,000 in ID order; the others (small) are read whole and sorted in code, so the order never depends on
  a database's collation. The check compares rows, highest IDs and a SHA-256 over every row's values per table.
- Tests (13), copying to MySQL in the CI MySQL job and to SQLite otherwise, with the parity test's work as data: copy and
  check, the source unchanged byte for byte, new IDs after the copied ones, a round trip back to SQLite identical,
  non-empty target, `--force` (asked, refused without a console, twice without asking), dry run, a source the API
  holds, a changed row caught by the checksum, `--switch` (and `ConnectionStrings:Mesh` cleared), wrong use without
  echoing a password. All 680 tests pass; CI #118 green (`mysql` included).
- Checked on a scratchpad copy of the owner's database (deleted afterwards): 7,375 rows copied to SQLite and checked in
  about 5 s, and no stored value is longer than the model allows (MySQL would refuse such a value). The copy into MySQL
  with real data is D-08's.

**D-06** (`f657042`): the self-check tries the database; Admins see it on the Device page.
- `MeshCore.Api --self-check` reads the API's settings as on start, but changes nothing: no data folder made, no
  password encrypted, and a database that doesn't exist yet isn't made (that passes: the API makes it on start). The
  release smoke test runs it in an empty package, so this case matters. It prints, for example,
  `Database: MySQL 8.4.3 (db:3306, database meshcore, user meshcore): reached, up to date`, or how many schema changes
  the API will make on start.
- It fails with the reason when the database can't be reached (3 s for a refused MySQL port), a setting is wrong, the
  password can't be decrypted by this user ("run the self-check as the user the API runs as"), or a newer version of
  MeshCore has used the database (schema changes this version doesn't know).
- `GET /api/v1/device` has a `database` section for Admins only (name, version, location; never the password); users
  get none. The Device page shows it in the Connection card. The start's log line has the version:
  `Database: SQLite 3.54.0 (…\meshcore.db), up to date`.
- Each database adds `Name`, `Location` and `VersionQuery` (`select sqlite_version()`, `select version()`).
- Tests (10): the self-check before the database exists (nothing made), up to date (file unchanged byte for byte), a
  change to make, a newer version's database, MySQL unreachable, a password this user can't decrypt, a wrong provider,
  MySQL reached (in the CI MySQL job); the device answer for an Admin and a user; the Device page for both. All 690
  tests pass; CI #120 green (`mysql` included).
- Checked in the simulator (scratch folders, loopback ports, deleted afterwards): the Device page shows
  "SQLite 3.54.0 (…\api-data\meshcore.db)" to the Admin.

**D-07** (`f9738e6`, fixes `6c20978`, `bc1663f`, `54d6e05`): the database move in the service scripts.
- **Linux:** `configure-services.sh migrate-database --to <Sqlite|MySql> [--connection "…"] [--password-stdin]` (and the
  command's other options). It stops `meshcore-api` and runs the copy as the `meshcore-api` user, with `--switch` into
  `/etc/meshcore-computer-client/api/appsettings.Local.json` (`meshcore-api`, mode 600). Then it starts the service
  again: on the copy, or on its old database when the copy didn't work. A password is asked for, hidden, when standard
  input is a terminal, and handed on through a pipe.
- **`--switch` now encrypts the password** with the keys of the user it runs as. As the API's user those are the API's
  keys; the running Linux service can't write its settings, so it couldn't encrypt the password itself. It also blanks
  `ConnectionStrings:Mesh` in the file it writes, when another settings file sets it. With `--from`, the settings' own
  password is left alone (on Windows it's the service's, which Administrator can't decrypt).
- **Windows:** `install-windows-service.ps1 -MigrateDatabase <Sqlite|MySql> [-DatabaseConnection "…"] [-ReplaceDatabase]`.
  It stops the services and runs the copy as Administrator with `--from` (the current MySQL password is asked for,
  hidden). It writes the three settings, with the new password plain and the file readable only by Administrators,
  SYSTEM and the service, then starts the services again and waits (60 s) until the API has encrypted the password with
  its own keys, as with the website password.
- **Install tests in CI:**
  - On linux-x64, the `.deb`'s API service moves to MySQL 8.4 in a throwaway container: copied and checked, the password
    encrypted and not in the file in plain text, the API's log, the self-check as `meshcore-api`, the website. Then it
    moves back to SQLite (`--force --force`, the old file kept).
  - On Windows, the services move to another SQLite file and back.
  - Green in CI #125 (macOS wasn't run there: GitHub had no macOS runner free) and in CI #126, every job.
- **Fixes along the way:**
  - A service that isn't installed (the bridge) was read under strict mode.
  - PowerShell splits an unquoted `-h127.0.0.1` at the dot, so the `mysql` client in the test got wrong arguments.
- **Tests:** 2 new ones (`--switch` blanks `ConnectionStrings:Mesh` set in another file; `--from` leaves alone a password this user can't decrypt), and the `--switch` test now checks the password is encrypted. All 692 tests pass.

**D-08:** the owner moves their own data to MySQL by hand, when ready, following `docs/DATABASE.md`; the radio part is
skipped for now (decided 2026-12-14). Question 4 (which MySQL server) stays open until then.

**D-09** (`8681eb9`): the guide, `docs/DATABASE.md`.
- **Which one:** when SQLite fits and when MySQL does; MySQL 8.0 and 8.4 only (no MariaDB, no 5.7); the users and keys
  stay files in the data folder.
- **Making the MySQL database and user:** the SQL, with `utf8mb4_bin` and privileges on that database only, and what
  the API does with them.
- **Moving the data:** for a console install, the Linux service and the Windows services, with every option and exit
  code. Then checking it: the copy's own check, the API's log line, the Device page, the self-check (also as the Linux
  service's user) and MySQL itself.
- **The settings,** environment variables for containers included; **backups** with `mysqldump` plus the data folder,
  or a SQLite copy; **going back** to SQLite with everything since the move, or to the untouched old file.
- **Problems:** a table of the program's own messages and what to do about each.
- SETUP's `Database` row is shorter and links the guide; its backups mention `mysqldump`. PLAN §2 (the commands) and
  §7 (the `Database` section) are updated, and README and the install guides link the guide. Every relative link and
  anchor in these files was checked.

**Released in v2.3.0** (2026-12-14, release run #26, tag on `ce732fd`, CI #130 green in every job): D-01 to D-07 and
D-09, with R-12. All 7 packages with checksums; the release text is `docs/release-notes/v2.3.0.md`.

**D-08** (2026-12-16, by the owner on their own install, with the steps from `docs/DATABASE.md`): their 2.4.0 install
(SQLite, started with `start-platform.ps1`) moved to a remote MySQL 8.0, reached over the internet.
- `migrate-database --to MySql --switch` copied 8,186 rows and checked every table. The API started on
  `MySQL 8.0.40 (…), up to date`, and the Device page shows MySQL. The API runs on it with the owner's Heltec as
  usual; messages arriving in MySQL over time wasn't checked separately.
- Found on the way:
  - With the server's port closed, `migrate-database` said only "The operation was canceled": Oracle's
    library throws that on a connect timeout. It should say it couldn't reach the server, and what to check.
  - The first copy ran without `--switch`, so the API stayed on SQLite. Copying again with `--force --switch` fixed it,
    including what had arrived since. The command could warn more plainly that the API still uses the old database.
- Both fixed in v2.4.1 (2026-12-16): "no connection to <server>:<port>" with what to check (in `migrate-database`,
  the log and `--self-check`), and a "Not switched" ending that says which database the API still uses and how to
  switch. Two rows added to the problems table in `docs/DATABASE.md`.
