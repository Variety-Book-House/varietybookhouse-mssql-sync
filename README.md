# VBH Product Sync (`VbhProductSync`)

A small Windows service for the store PC. It runs next to the billing SQL Server (2008 R2) and pushes every **new product** and every **stock change** to the website (`POST /api/sync/products`, Neon `products` table). It has two modes, chosen by `"mode"` in `sync.config.json`:

| | **`polling`** (default) | `triggers` |
|---|---|---|
| Changes in the billing database | **None.** No table, row, trigger, queue, procedure, view, no Service Broker. The service only runs `SELECT` | Log, dead-letter, flag and hash tables, a view, a procedure, a Service Broker queue and two triggers on `Product_Info` and `Admin_Stock` (`sql/install.sql`) |
| SQL permissions | `SELECT` on 5 tables (`sql/create-readonly-login.sql`) | Broker, log tables, reconcile procedure (`sql/create-sync-login.sql`) |
| Install needs billing closed | No | Yes, once (enabling Service Broker needs exclusive access) |
| Where the sync state lives | A local file on the store PC (`polling-state.bin`) | Tables inside the billing database |
| How a change is found | Every 60 s one cheap checksum query; if it moved, or once an hour regardless, a full comparison of every product's hash | A trigger logs the row at once and rings a Service Broker doorbell |
| Delay between a billing edit and the website | Up to `polling.intervalSeconds` (60 s) | A few seconds (5 s debounce) |
| Changes it cannot see | None: `TRUNCATE`, bulk loads, restored backups and renamed publishers all change the hash, so the comparison finds them | `TRUNCATE`, bulk loads without `FIRE_TRIGGERS`, disabled triggers, master renames, restores; the nightly reconcile catches them once a day |
| Load on billing | One 70 ms probe per minute, one 0.9 s pass per hour (103 825 products, one thread, see [Cost](#cost-and-safety-measures)) | A trigger insert per write; a nightly pass |
| Lose the state | Run `baseline` or `catchup` again | The tables are in the database backup |
| Undo | Stop the service, `DROP` the reader login | `uninstall.sql` |

**Existing installs:** a config without `"mode"` now means `polling`. An install that uses the triggers must add `"mode": "triggers"` before the new service version starts. Both modes share the payload, the website contract, batching, retries, dead letters, backoff, logging and DPAPI secrets (see [docs/CONTRACT.md](docs/CONTRACT.md)).

## Polling mode (default)

```
 Billing app ──writes──► Product_Info / Admin_Stock / masters      (SQL Server 2008 R2, NOT modified by us)
                              ▲  SELECT only (login vbh_reader)
   VbhSync.exe (Windows service, .NET Framework 4.8, LocalService)
     every 60 s   PROBE  one query -> one number (CHECKSUM_AGG over the synced columns)
                    unchanged and the last full pass is < 60 min old?  -> do nothing
                  FULL PASS  one query -> Product_ID + SHA1 of (title, barcode, MRP, publisher, subject, author, stock Qty)
                  DIFF against the state file:   not in state -> "created" (full payload)
                                                 hash differs -> "updated" (stock)
                                                 in state, gone from billing -> forgotten, NEVER sent
                  SEND  at most polling.maxPerCycle products; the existing SyncEngine posts batches of <= 100,
                        reads each answer, retries `error`s, dead-letters the rest
                  STATE  a product's hash is stored exactly when the website answered for it
                              │ HTTPS (TLS 1.2), Authorization: Bearer <key>
                              ▼
   www.varietybookhouse.com  POST /api/sync/products  -> match by barcode -> Neon products
   %ProgramData%\VbhSync\polling-state.bin   (+ .bak, .lock)   the only thing the service writes, and it is on the PC, not in SQL Server
```

**The state file** holds, per Product_ID, the hash the website last settled, the attempt count of products that keep failing, the dead-letter list (Product_ID, reason, time, hash), the last probe, the time of the last full pass and the baseline time. About 28 bytes per product: 2.9 MB for 103 825 products, loaded in under 10 ms. Saves are atomic: the new version is written to `polling-state.bin.tmp`, flushed to disk, then `File.Replace`d over the old one, which is kept as `polling-state.bin.bak`. A crash leaves the old file or the new one. A SHA-256 over the content detects damage. If the file is damaged the `.bak` is used (a few products may be sent again, and the log says so). If both are unusable, or the file is missing, **nothing is sent** until you run `baseline` or `catchup`; the service logs that warning at every interval instead of silently re-sending the catalogue. A damaged file is kept beside it as `.corrupt`. One process at a time may write it (`polling-state.bin.lock`): the service holds the lock, so stop the service before running `baseline`, `catchup` or `--once`.

**Baseline or catchup first.** The service refuses to send anything until the state has a baseline:

- `VbhSync.exe baseline` records the current hash of every product as "already synced" and sends **nothing**. This is the install-day command: the website was already filled from the catalogue. It refuses to run again unless you add `--force`, because it hides every difference found so far.
- `VbhSync.exe catchup` sends **every** tracked product once, as `created` with the full payload, then records the baseline. The website only ever updates stock for a barcode it already has and inserts an unknown barcode as an inactive product, so it is safe. Use it after a lost state file, or to bring in products created after the backup the website was filled from. `--limit <n>` sends only n products and can be repeated: the run is resumable (products answered before are skipped) and the baseline is recorded when nothing is left. With a baseline in place it needs `--force` and starts over.
- Both take `--dry-run` (prints counts, sends nothing, writes nothing, takes no lock).

**What a product answer does to the state** (the same table as triggers mode, see [docs/CONTRACT.md](docs/CONTRACT.md)): `updated`, `inserted` and every `skipped_*` store the hash (settled). `invalid` is put on the dead-letter list **and** its hash is stored, so it is not sent again until the product changes. `error` (or an unknown status, or a missing result) counts an attempt; at `sync.maxAttempts` (3) the product is dead-lettered without storing its hash. A rejected body (400, 413, 422) dead-letters its chunk the same way. HTTP 401, 403, 404, 503, 5xx, 408, 429, timeouts and network errors leave everything untouched and the loop backs off (5 s doubling to 5 min, never shorter than the interval). A dead-lettered product is left alone while it is unchanged; it is tried again when it changes in billing or after 24 hours, whichever comes first (triggers mode does the same through its nightly reconcile).

### Cost and safety measures

- **Read-only.** Every statement is in [`PollingSql.cs`](src/Vbh.Sync.Core/PollingSql.cs) (one file of SQL text, linted for 2008 R2 by `tests/sql/lint-2008.sh`). They are `SELECT`s plus connection settings (`SET NOCOUNT ON`, `DEADLOCK_PRIORITY LOW`, `LOCK_TIMEOUT`). No temp tables, no transactions. A unit test rejects any write keyword in them, an integration test runs the whole service logic with a `SELECT`-only login and proves with a before/after catalogue snapshot that nothing changed.
- **Polite.** `MAXDOP 1` (one CPU thread), `READ COMMITTED` (no dirty reads, shared locks are released row by row), `DEADLOCK_PRIORITY LOW` (if there is ever a deadlock the service is the victim, not billing) and a 20 s `LOCK_TIMEOUT` (if billing holds a lock that long the round fails, is logged and is retried; nothing is half-applied). Measured on the restored catalogue (103 825 products, SQL Server 2022 in Docker): probe 70 ms, full pass 0.9 s.
- **The probe is only an optimisation.** `CHECKSUM_AGG(BINARY_CHECKSUM(...))` can collide and ignores row order, so the full pass also runs every `polling.fullScanMinutes` (60) no matter what the probe says, and after any round that left something unfinished (a backlog, a retry, an HTTP failure) the stored probe is forgotten, so the next interval does a full pass. A change the probe misses is therefore found within an hour.
- **Probe before the pass, hash before the payload.** The probe is read before the full pass, so an edit made in between only causes one extra pass. The hash that is stored is the one read by the full pass, before the product rows are loaded for the payload, so the state is never newer than what was sent: an edit made in that window is sent again next round, never lost.
- **Guards.** A read that returns no products while the state tracks some is treated as a wrong database or a reload in progress: nothing is changed or sent. Products with an empty or `0` barcode are not tracked; a product that loses its barcode is simply forgotten. A barcode shared by several products sends only the newest `Product_ID` as before (`barcodeShared`).
- **Statistics.** SQL Server can auto-create optimiser column statistics (`_WA_Sys_*`) when a read query needs them. They are internal, invisible to billing and are created by any `SELECT` from any tool. The snapshot test counts them; on the restored catalogue none were created.
- **One honest caveat.** The read-only login is a login plus a database user with five `SELECT` grants. That is security metadata in the billing database, created once by `create-readonly-login.sql`. If you want literally nothing, point `sql.connectionString` at any existing account that can read those five tables (`check` warns if that account can also write) and skip the script.

### Install on the store PC (polling mode)

Prerequisites: Windows 7 SP1 or later with **.NET Framework 4.8**, SQL Server mixed-mode authentication enabled (or use an existing login), an Administrator command prompt. On the website, `MSSQL_SYNC_API_KEY` must be set for the target environment (and `MSSQL_SYNC_ALLOW_INSERT=true` if new products should be created). Billing can stay open the whole time; nothing is installed in the billing database and no exclusive access is needed.

1. Unzip `VbhSync-<version>.zip` to `C:\Program Files\VbhSync\`.
2. Create the SELECT-only login (skip if you use an existing account):
   ```bat
   set SyncPassword=<a long random password>
   sqlcmd -S . -E -d Variety_Book_House_DB_New -b -i sql\create-readonly-login.sql
   ```
3. Encrypt the two secrets **on this PC** (each reads the secret with hidden input and prints a `dpapi:...` line):
   ```bat
   cd "C:\Program Files\VbhSync"
   VbhSync.exe protect-secret      (type the vbh_reader SQL password)
   VbhSync.exe protect-secret      (type the website API key)
   ```
4. `copy sync.config.example.json sync.config.json`, paste the two `dpapi:` values into `Password=` and `apiKey`, check `Server=`, `Database=` and `instanceName`. The example already says `"mode": "polling"`.
5. Verify (every line `PASS`; the "no baseline" line is a `WARN` until step 6):
   ```bat
   VbhSync.exe check
   VbhSync.exe --dry-run
   ```
6. Record where the sync starts. The website was already filled from the catalogue, so:
   ```bat
   VbhSync.exe baseline --dry-run      (how many products would be recorded)
   VbhSync.exe baseline
   ```
   (If the website is empty or behind, run `VbhSync.exe catchup --dry-run`, then `VbhSync.exe catchup` instead.)
7. Install and start the service (no SQL script is involved):
   ```bat
   VbhSync.exe install
   sc start VbhProductSync
   ```
   `install` creates the service (Automatic Delayed Start, `NT AUTHORITY\LocalService`, depends on the SQL Server service, restarts after 1, 5 and 15 minutes on failure), the Event Log source, and gives LocalService write access to `%ProgramData%\VbhSync` (and to the folder of `polling.stateFile` if you moved it). If you ran `baseline` first, the state file already sits there.

Uninstall: `VbhSync.exe uninstall`; optionally `DROP USER [vbh_reader]` in the billing database and `DROP LOGIN [vbh_reader]`, then delete `%ProgramData%\VbhSync`. Switching to triggers mode: see [sql/README.md](sql/README.md) and set `"mode": "triggers"`.

### Configuration (polling)

```json
{
  "mode": "polling",
  "sql": { "connectionString": "Server=.;Database=Variety_Book_House_DB_New;User Id=vbh_reader;Password=dpapi:AQAAANCMnd8B...;Connect Timeout=15", "instanceName": "MSSQLSERVER" },
  "api": { "baseUrl": "https://www.varietybookhouse.com", "apiKey": "dpapi:AQAAANCMnd8B...", "timeoutSeconds": 60 },
  "polling": { "intervalSeconds": 60, "fullScanMinutes": 60, "maxPerCycle": 5000, "stateFile": "" },
  "sync": { "batchSize": 100, "maxAttempts": 3, "logReadLimit": 1000 }
}
```

- `polling.intervalSeconds` (5 to 86400, default 60): how often the probe runs. `fullScanMinutes` (1 to 10080, default 60): the full comparison runs at least this often. `maxPerCycle` (1 to 100000, default 5000): most products one round may send, lowest `Product_ID` first, so a big difference (a `TRUNCATE` of the stock table, a bulk load) cannot flood the website; the rest follows in the next rounds, which are full passes until the backlog is gone. `stateFile`: empty means `%ProgramData%\VbhSync\polling-state.bin`; environment variables such as `%ProgramData%` are expanded.
- `sync.batchSize`, `maxAttempts` and `logReadLimit` mean the same as in triggers mode. `debounceSeconds`, `safetyPollMinutes` and the `reconcile` section are ignored in polling mode.
- Secrets, `instanceName` and `baseUrl` rules are as in [Configuration](#configuration-triggers-mode).

### Commands (polling mode)

| Command | What it does |
|---|---|
| `VbhSync.exe` (from the SCM) | runs as the Windows service: a round every `intervalSeconds` |
| `VbhSync.exe --console` (or `run`) | the same loop in a console window; Ctrl+C stops it |
| `VbhSync.exe --once` | full passes now until nothing is left to send, then exits (refuses without a baseline) |
| `VbhSync.exe --dry-run` | one full pass: prints the counts (tracked, new, changed, unchanged, removed, dead, deferred); sends nothing, writes nothing |
| `VbhSync.exe baseline [--dry-run] [--force]` | record the current state as already synced, send nothing |
| `VbhSync.exe catchup [--dry-run] [--limit <n>] [--force]` | send every product once as `created`, then record the baseline |
| `VbhSync.exe check` | PASS/FAIL: config, SELECT access, whether the login could write, probe and full-pass timing, state file, baseline, website probe |
| `VbhSync.exe protect-secret` / `install` / `uninstall` | as in triggers mode |

`reconcile` exists only in triggers mode. Every mode accepts `--config <path>`.

| Symptom | Likely cause / fix |
|---|---|
| Log repeats `No baseline has been recorded ... NOTHING is read or sent` | expected until `VbhSync.exe baseline` (or `catchup`) was run. Also shown after the state file was lost or damaged |
| `The state file ... is damaged ... the previous save was used` | the `.bak` was used; a few products are sent again. Nothing to do |
| `The state file ... cannot be used` | both files are damaged. Run `baseline` (website in sync) or `catchup`; the damaged file is kept as `.corrupt` |
| `Another VbhSync process is using the state file` | the service is running: `sc stop VbhProductSync` before `baseline`, `catchup` or `--once` |
| `check`: `the SQL login CAN write` | use `sql/create-readonly-login.sql`; the service never writes, but the login should not be able to |
| `error 229 ... SELECT permission was denied` | the login lacks `SELECT` on one of the five tables |
| `error 1222 ... Lock request time out` | billing held a lock for 20 s; the round is retried. Repeats mean a long transaction in billing |
| `the database returned no products but N are tracked` | wrong `Database=`, or billing is reloading the tables; the next round re-checks |
| `request rejected` / `invalid` dead letters | as in [docs/CONTRACT.md](docs/CONTRACT.md); the list is in the state file and `check` shows the count |

## Triggers mode

Everything in this part is the original design, selected with `"mode": "triggers"`. It installs objects inside the billing database with `sql/install.sql` and needs a one-time exclusive-access window. Why it is built this way:

- **No polling while idle.** The service blocks in one `WAITFOR (RECEIVE ...)` on a Service Broker queue. A trigger rings this doorbell when billing writes a product or stock row.
- **Billing can never break.** The triggers only append to `dbo.VBH_Change_Log` and ring the doorbell on a best-effort basis (see `sql/install.sql`). If the service is stopped, the log simply grows, and the service catches up on its next start.
- **State-based.** The service sends the *current* row for each changed product, so ten edits become one update.
- **Nothing is lost silently.** Log rows are deleted only after the website answers. Rows that cannot be synced move to `dbo.VBH_Change_Dead`, with the reason.
- **A nightly safety net.** Triggers cannot see `TRUNCATE`, bulk loads without `FIRE_TRIGGERS`, or anything that happened while a trigger was off. Once a day the service compares every product with what it last synced and queues the differences into the same change log, so the normal pipeline sends them (see [Nightly reconcile](#nightly-reconcile-triggers-mode)).

### Architecture (triggers mode)

```
 Billing app ──writes──► Product_Info / Admin_Stock            (SQL Server 2008 R2)
                              │ AFTER INSERT/UPDATE/DELETE triggers (sql/install.sql)
                              ▼
                 dbo.VBH_Change_Log (LogId, Product_ID, Source P/S, Op I/U/D, ChangedAt, Attempts)
                              │ + doorbell: dbo.VBH_Ring_Doorbell -> //VBH/Sync/Wake on dbo.VBH_Sync_Queue
                              ▼
   VbhSync.exe (Windows service, .NET Framework 4.8, LocalService)
     BrokerListener   WAITFOR RECEIVE (timeout = safetyPollMinutes) -> END CONVERSATION -> Pending = 0
     SyncLoop         debounce 5 s -> drain until the log is empty -> backoff on errors
     SyncEngine       read <= 1000 log rows -> 2 queries for current rows -> PayloadBuilder
                      -> POST chunks of <= 100 -> delete / retry / dead-letter by LogId
                              │ HTTPS (TLS 1.2), Authorization: Bearer <key>
                              ▼
   www.varietybookhouse.com  POST /api/sync/products  -> match by barcode -> Neon products
```

| Project | Target | Contents |
|---|---|---|
| `src/Vbh.Sync.Core` | netstandard2.0 | config + secret loading, `PayloadBuilder`, `SyncEngine`, `HttpSyncApi`, `Backoff`, logging; triggers mode: `SyncLoop`, `ReconcileScheduler`; polling mode: `PollingSyncer`, `PollingLoop`, `PollingChangeStore`, `PollingState` + `FilePollingStateStore`, `PollingSql` |
| `src/Vbh.Sync.Data` | netstandard2.0 | `SqlProductReader` (both modes), `SqlPollingSource` (polling); `SqlChangeStore` (log, hashes, reconcile), `BrokerListener` (triggers) (System.Data.SqlClient, 2008 R2 T-SQL) |
| `src/Vbh.Sync.Service` | net48 | `VbhSync.exe`: CLI modes, Windows service, DPAPI, Event Log, install |
| `sql/` | T-SQL | polling: `create-readonly-login.sql`. triggers: `preflight.sql`, `install.sql`, `create-sync-login.sql`, `uninstall.sql`, `drop-sync-login.sql` |

What is sent, and how each website answer is handled, is described in [docs/CONTRACT.md](docs/CONTRACT.md). In short: new products (barcode not yet on the website) are sent with title, MRP, author, publisher, subject and stock. Existing products only ever get their **stock** updated. Products with an empty or `0` barcode are skipped. When a barcode appears on several MSSQL products, only the newest `Product_ID` is synced. MSSQL deletes are ignored.

## Build and test (any OS with the .NET 10 SDK)

```sh
dotnet build VbhSync.sln -c Release
dotnet test tests/Vbh.Sync.Core.Tests -c Release

# Integration tests: real SQL Server in Docker with the .bak mounted at /backup. They RESTORE uniquely named scratch
# databases (triggers mode: plus sql/install.sql; polling mode: the billing schema as it is, no install), test, and DROP them.
# The runner makes a temporary sysadmin login INSIDE the container (the SA password never leaves it) and drops it again:
DOCKER_HOST=unix:///path/to/docker.sock tests/run-integration.sh
# or point it at any disposable server yourself:
# export VBH_SYNC_TEST_CONN="Server=127.0.0.1,14330;User Id=<sysadmin>;Password=<pw>;TrustServerCertificate=true;Encrypt=false"
# dotnet test tests/Vbh.Sync.Integration.Tests -c Release
tests/sql/run.sh              # the T-SQL scripts against a scratch database (about 300 assertions)
tests/sql/lint-2008.sh        # no syntax newer than SQL Server 2008 R2 in sql/*.sql and PollingSql.cs

./scripts/publish.sh   # -> dist/VbhSync-<version>.zip (exe, dlls, config example, sql/, README)
```

The net48 project compiles on macOS and Linux through `Microsoft.NETFramework.ReferenceAssemblies`, but `VbhSync.exe` runs only on Windows.

## Configuration (triggers mode)

`sync.config.json` sits next to `VbhSync.exe` (or pass `--config <path>`). Start from `sync.config.example.json` and set `"mode": "triggers"` (the example says `polling`; a config without `mode` means `polling`):

```json
{
  "mode": "triggers",
  "sql": {
    "connectionString": "Server=.;Database=Variety_Book_House_DB_New;User Id=vbh_sync;Password=dpapi:AQAAANCMnd8B...;Connect Timeout=15",
    "instanceName": "MSSQLSERVER"
  },
  "api": { "baseUrl": "https://www.varietybookhouse.com", "apiKey": "dpapi:AQAAANCMnd8B...", "timeoutSeconds": 60 },
  "sync": { "batchSize": 100, "debounceSeconds": 5, "debounceMaxSeconds": 30, "safetyPollMinutes": 5, "maxAttempts": 3, "logReadLimit": 1000 },
  "reconcile": { "enabled": true, "timeOfDay": "03:00", "maxEnqueue": 5000 }
}
```

- **Secrets.** `dpapi:<base64>` values come from `VbhSync.exe protect-secret`. They are encrypted with Windows DPAPI (machine scope, so LocalService can read them) and only decrypt **on the PC that created them**. In `connectionString`, only the value of `Password=` (or `PWD=`) is a `dpapi:` token. At startup it is decrypted and put back into the connection string in memory, and the file is never rewritten. `apiKey` is a single token. Plain-text values still work for testing but log a warning.
- `instanceName`: `MSSQLSERVER` for the default instance, otherwise the named instance (for example `SQLEXPRESS`). It sets the service dependency (`MSSQL$SQLEXPRESS`).
- `baseUrl` must be `https://`. `http://` is accepted only for `localhost`.
- `batchSize` is 1 to 200 items per request. `safetyPollMinutes` sets how often the log is drained even if no doorbell rings. `debounceSeconds` sets how long to wait for more changes after a wake, capped at `debounceMaxSeconds`. `maxAttempts` is how many website `error` results are allowed before a row is dead-lettered.
- `reconcile.enabled` turns the nightly job on or off (default on; it still does nothing until a baseline exists). `timeOfDay` is the local 24-hour time (`"03:00"`) after which the day's run becomes due. `maxEnqueue` (1 to 100000, default 5000) caps how many products one run may queue. The whole section is optional.

## Install on the store PC (triggers mode)

Prerequisites: Windows 7 SP1 or later with **.NET Framework 4.8**, SQL Server mixed-mode authentication enabled, and an Administrator command prompt. On the website, `MSSQL_SYNC_API_KEY` must be set for the target environment (and `MSSQL_SYNC_ALLOW_INSERT=true` if new products should be created).

1. **Back up the database** and close the billing app on every PC (`install.sql` needs exclusive access once, to enable Service Broker).
2. Unzip `VbhSync-<version>.zip` to `C:\Program Files\VbhSync\`.
3. SQL objects (from `C:\Program Files\VbhSync\sql`):
   ```bat
   sqlcmd -S . -E -d Variety_Book_House_DB_New -b -i preflight.sql
   sqlcmd -S . -E -d Variety_Book_House_DB_New -b -i install.sql
   set SyncPassword=<a long random password>
   sqlcmd -S . -E -d Variety_Book_House_DB_New -b -i create-sync-login.sql
   ```
   Billing can be reopened now.
4. Encrypt the two secrets **on this PC**. Each command reads the secret from the keyboard with input hidden, and prints a `dpapi:...` line:
   ```bat
   cd "C:\Program Files\VbhSync"
   VbhSync.exe protect-secret      (type the vbh_sync SQL password)
   VbhSync.exe protect-secret      (type the website API key)
   ```
5. `copy sync.config.example.json sync.config.json`, then paste the two `dpapi:` values into `Password=` and `apiKey`. Check `Server=`, `Database=` and `instanceName`.
6. Verify the setup. Every line should be `PASS` (the reconcile line is a `WARN` until step 8 is done):
   ```bat
   VbhSync.exe check
   VbhSync.exe --dry-run           (shows what the website would do; changes nothing)
   ```
7. Install and start the service:
   ```bat
   VbhSync.exe install
   sc start VbhProductSync
   ```
   `install` creates the service with these settings: Automatic (Delayed Start), runs as `NT AUTHORITY\LocalService`, depends on the SQL Server service, and restarts after 1 min, 5 min and 15 min on failure. It also creates the Event Log source `VbhProductSync` and grants LocalService write access to `%ProgramData%\VbhSync`.

8. **Take the reconcile baseline** once the website is in sync with the database, that is after the first `VbhSync.exe --once` has finished and the change log is empty. It records the current state of every product as "already synced" and queues nothing:
   ```bat
   VbhSync.exe reconcile --baseline --dry-run     (how many products would be recorded)
   VbhSync.exe reconcile --baseline
   ```
   Until this is done the nightly job refuses to run and logs a warning once a day.

Uninstall: `VbhSync.exe uninstall`, then `sqlcmd ... -i drop-sync-login.sql` and `sqlcmd ... -i uninstall.sql`.

### Upgrading an install that has no reconcile job yet

Nothing is lost and billing is not interrupted (Broker is already on, so no exclusive access is needed). With a fresh backup:

1. Stop the service (`sc stop VbhProductSync`) and replace the files in `C:\Program Files\VbhSync` (keep `sync.config.json`).
2. `sqlcmd ... -i install.sql` (adds the hash table, the hash view and `dbo.VBH_Reconcile`, plus two columns on `VBH_Sync_State`; keeps the log, dead letters and triggers), then `sqlcmd ... -i create-sync-login.sql` with the same `SyncPassword` (grants `vbh_sync` the new objects; it is idempotent).
3. Optionally add the `reconcile` section to `sync.config.json` (the defaults apply without it), run `VbhSync.exe check`, start the service.
4. Take the baseline (step 8 above). Until then everything else works as before.

An old service against the new SQL, or a new service against the old SQL, keeps syncing: recording hashes is best effort and fails with one warning in the log, not with a broken sync.

## Modes (triggers mode)

| Command | What it does |
|---|---|
| `VbhSync.exe` (from the SCM) | runs as the Windows service |
| `VbhSync.exe --console` | the same loop in a console window; Ctrl+C stops it |
| `VbhSync.exe --once` | drains the change log until it is empty, then exits |
| `VbhSync.exe --dry-run` | one cycle with `?dryRun=1`, prints the per-status summary, changes nothing |
| `VbhSync.exe check` | PASS/FAIL for config, SQL login, change log access, reconcile baseline, Broker and queue health, and a website probe |
| `VbhSync.exe reconcile [--dry-run] [--limit <n>]` | one reconcile now: queue the products that differ from what was last synced. `--dry-run` only prints the counts |
| `VbhSync.exe reconcile --baseline [--dry-run] [--force]` | record the current state of all products as "already synced" and queue nothing. Refused when a baseline exists unless `--force` |
| `VbhSync.exe protect-secret` | reads a secret from stdin (never from the command line) and prints its `dpapi:` form |
| `VbhSync.exe install` / `uninstall` | creates or removes the Windows service (Administrator) |

Every mode accepts `--config <path>`.

## Logs and troubleshooting

- Text logs are in `%ProgramData%\VbhSync\logs\sync-yyyyMMdd.log` (one file per day, 14 days kept). Warnings and errors also go to **Event Viewer > Windows Logs > Application**, source `VbhProductSync`. The API key, the SQL password and request bodies are never logged.
- See what is waiting: `SELECT COUNT(*) FROM dbo.VBH_Change_Log;`. See what failed for good: `SELECT TOP 50 * FROM dbo.VBH_Change_Dead ORDER BY DeadId DESC;`. To retry a dead row, make any change to that product in billing, which logs it again.

| Symptom | Likely cause / fix |
|---|---|
| `check`: website probe HTTP 401 | API key differs from `MSSQL_SYNC_API_KEY` on the website. Run `protect-secret` again and update the config |
| `check`: HTTP 503 | `MSSQL_SYNC_API_KEY` is not set on that website environment |
| `check`: HTTP 404 | wrong `baseUrl`, or the route is not deployed there |
| `config ... could not be decrypted` | the `dpapi:` value was made on another PC. Run `protect-secret` on this PC |
| `Nightly reconcile is enabled but has NO BASELINE` in the log | expected until `VbhSync.exe reconcile --baseline` was run once. Or set `reconcile.enabled` to `false` |
| `Nightly reconcile failed ... will be retried` | the log line has the SQL error. Usually the SQL scripts were not upgraded: run `install.sql` and `create-sync-login.sql` from this release |
| `VBH_Reconcile: another reconcile or baseline is running` | two runs started together (service and console); wait a minute and retry |
| Log keeps growing, `website unavailable` in the log | internet or website down. The service retries with backoff (5 s doubling to 5 min) and catches up on its own |
| `Service Broker is disabled` warning | usually after a database restore. With billing closed: `ALTER DATABASE [Variety_Book_House_DB_New] SET NEW_BROKER WITH ROLLBACK IMMEDIATE` (or `ENABLE_BROKER`). Sync still runs every `safetyPollMinutes` in the meantime |
| `queue ... was disabled; it has been re-enabled` | the service fixed it itself. It is only a problem if it repeats |
| Could not connect / login failed | mixed-mode auth is off, `vbh_sync` is missing (run `create-sync-login.sql`), or `Server=` is wrong |
| HTTPS fails on Windows 7 | install .NET 4.8 and the Windows TLS 1.2 updates (KB3140245 + the "DefaultSecureProtocols" registry setting) |

## Nightly reconcile (triggers mode)

The triggers log every ordinary `INSERT`, `UPDATE` and `DELETE`. They cannot see `TRUNCATE`, `BULK INSERT`/`bcp`/`SqlBulkCopy` without `FIRE_TRIGGERS`, a trigger that was disabled or dropped, renamed publisher/subject/author masters, a restored backup, or anything that happened while objects were being altered. The reconcile finds those differences and puts them into `dbo.VBH_Change_Log`. **It is not a second sync path:** the drain, payload, retry and dead-letter logic send the products as before.

**What it compares.** `dbo.VBH_Product_Hash` (a view, the only place the hash is defined) gives one SHA1 per product over: title, barcode, MRP, publisher name, subject name, author name and stock `Qty` (trimmed; names come through the masters exactly like the service reads them). Only products with a usable barcode are included (empty and `0` are never sent anyway). `dbo.VBH_Sync_Hash` holds the hash each product had **when the website last answered for it**: the service writes it at the end of every successful cycle (`updated`, `inserted`, any `skipped_*`, and `invalid`, which would be rejected the same way every night).

**What a run does** (`dbo.VBH_Reconcile`, set-based, one transaction, guarded by an application lock so two runs cannot overlap):

| Finding | Action |
|---|---|
| product has no stored hash | queue `(P, I)`: sent as `created` (the website matches by barcode, so an existing product just gets its stock) |
| stored hash differs | queue `(P, U)`: sent as `updated` |
| already waiting in the change log | skipped (the normal pipeline sends the current state anyway) |
| stored hash of a product that is gone or has no usable barcode | the hash row is removed; deletes are never sent |

At most `reconcile.maxEnqueue` products are queued per run, lowest `Product_ID` first, so a first run against 100 000 differences cannot flood the website. The log line says how many remain, and the next run continues. The run rings the doorbell, so a running service drains at once.

**When it runs.** The service checks after every successful drain, so at the latest one `safetyPollMinutes` after `reconcile.timeOfDay`. It runs at most once per scheduled day: the time of the last run is stored in `dbo.VBH_Sync_State` (UTC), so restarts and a `reconcile` from the console count, and a night the PC was off is caught up on the next start. It never starts while a drain is failing or running, because it runs on the same loop between drains. After a failed run it waits an hour before trying again.

**The baseline is an explicit step.** With an empty hash table every product would look new and the first run would queue the whole catalogue. Therefore `reconcile --baseline` records the current state as synced and queues nothing, and the scheduled job refuses to run (one warning per day in the log) until that has been done. Run it **only when the website really matches the database** (after the first `--once` finished). Taking it again later needs `--force`, because it hides every difference found so far.

Useful operations:

```bat
VbhSync.exe reconcile --dry-run                 what would be queued (counts only)
VbhSync.exe reconcile                           queue the differences now (up to the cap, or --limit n)
VbhSync.exe --once                              send them now if the service is not running
```
```sql
DELETE FROM dbo.VBH_Sync_Hash WHERE Product_ID = 123;   -- treat one product as never synced; the next reconcile queues it as "created"
DELETE FROM dbo.VBH_Sync_Hash;                           -- re-send everything, a batch of maxEnqueue per night
```

Notes and limits:

- The hash covers title, MRP and the names although the website only ever changes **stock** on products it already has. A renamed publisher therefore queues stock-only `updated` items for its products: harmless, and bounded by the cap. The fields matter for products the website does not have yet.
- A product whose website result is `error` three times is dead-lettered **without** recording its hash, so the reconcile retries it the next night. A product the website calls `invalid` is recorded and not retried until it changes.
- The hash is recorded from the database as it is when the website answers, not from the row that was sent. A change made without triggers in that few-millisecond window would not be noticed; changes made with triggers are logged and sent anyway.
- If the hash definition in `sql/install.sql` is ever changed, every product differs: take a new baseline (`reconcile --baseline --force`) right after installing it.
- The job needs the current `sql/install.sql` and `sql/create-sync-login.sql` (see [Upgrading](#upgrading-an-install-that-has-no-reconcile-job-yet)). `VbhSync.exe check` shows the baseline state.

## Known limits

- The reconcile detects differences once a day. Between a blind change and the next run, the website is not updated.
- Windows 7 needs .NET Framework 4.8 and TLS 1.2 support. The service forces TLS 1.2 in code, but the OS must support it.
- Not verified on real hardware yet: the Windows service lifecycle (install, delayed start, recovery), DPAPI, Event Log writes and `sc.exe` install all run only on Windows and were built on macOS. Rehearse on the store PC (or a Windows VM) with `check` and `--dry-run` before going live.
- The SQL (both modes) was tested on SQL Server 2022 and linted for 2008 R2 syntax. It has not been executed on 2008 R2.
- Polling mode: a billing edit reaches the website within `polling.intervalSeconds` (60 s), not at once. It cannot tell a product that was deleted and re-created with the same id and data from an unchanged one (nothing to send either way). The state file lives only on the store PC: if the disk dies, run `baseline` or `catchup` again.
- `Admin_Stock` is expected to have one row per product. If there are several, the first row read is used.
