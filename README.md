# VBH Product Sync (`VbhProductSync`)

A small Windows service for the store PC. It runs next to the billing SQL Server (2008 R2) and pushes every **new product** and every **stock change** to the website (`POST /api/sync/products`, Neon `products` table).

Why it is built this way:

- **No polling while idle.** The service blocks in one `WAITFOR (RECEIVE ...)` on a Service Broker queue. A trigger rings this doorbell when billing writes a product or stock row.
- **Billing can never break.** The triggers only append to `dbo.VBH_Change_Log` and ring the doorbell on a best-effort basis (see `sql/install.sql`). If the service is stopped, the log simply grows, and the service catches up on its next start.
- **State-based.** The service sends the *current* row for each changed product, so ten edits become one update.
- **Nothing is lost silently.** Log rows are deleted only after the website answers. Rows that cannot be synced move to `dbo.VBH_Change_Dead`, with the reason.
- **A nightly safety net.** Triggers cannot see `TRUNCATE`, bulk loads without `FIRE_TRIGGERS`, or anything that happened while a trigger was off. Once a day the service compares every product with what it last synced and queues the differences into the same change log, so the normal pipeline sends them (see [Nightly reconcile](#nightly-reconcile)).

## Architecture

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
| `src/Vbh.Sync.Core` | netstandard2.0 | config + secret loading, `PayloadBuilder`, `SyncEngine`, `SyncLoop`, `ReconcileScheduler`, `Backoff`, `HttpSyncApi`, logging |
| `src/Vbh.Sync.Data` | netstandard2.0 | `SqlChangeStore` (log, hashes, reconcile), `BrokerListener` (System.Data.SqlClient, 2008 R2 T-SQL) |
| `src/Vbh.Sync.Service` | net48 | `VbhSync.exe`: CLI modes, Windows service, DPAPI, Event Log, install |
| `sql/` | T-SQL | `preflight.sql`, `install.sql`, `create-sync-login.sql`, `uninstall.sql`, `drop-sync-login.sql` |

What is sent, and how each website answer is handled, is described in [docs/CONTRACT.md](docs/CONTRACT.md). In short: new products (barcode not yet on the website) are sent with title, MRP, author, publisher, subject and stock. Existing products only ever get their **stock** updated. Products with an empty or `0` barcode are skipped. When a barcode appears on several MSSQL products, only the newest `Product_ID` is synced. MSSQL deletes are ignored.

## Build and test (any OS with the .NET 10 SDK)

```sh
dotnet build VbhSync.sln -c Release
dotnet test tests/Vbh.Sync.Core.Tests -c Release

# Integration tests: real SQL Server in Docker with the .bak mounted at /backup.
# They RESTORE a uniquely named scratch DB, run sql/install.sql, test, and DROP it.
export VBH_SYNC_TEST_CONN="Server=127.0.0.1,14330;User Id=sa;Password=$(cat /path/to/sa.pw);TrustServerCertificate=true;Encrypt=false"
dotnet test tests/Vbh.Sync.Integration.Tests -c Release

./scripts/publish.sh   # -> dist/VbhSync-<version>.zip (exe, dlls, config example, sql/, README)
```

The net48 project compiles on macOS and Linux through `Microsoft.NETFramework.ReferenceAssemblies`, but `VbhSync.exe` runs only on Windows.

## Configuration

`sync.config.json` sits next to `VbhSync.exe` (or pass `--config <path>`). Start from `sync.config.example.json`:

```json
{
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

## Install on the store PC (step by step)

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

## Modes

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

## Nightly reconcile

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
- The SQL was tested on SQL Server 2022 and linted for 2008 R2 syntax. It has not been executed on 2008 R2.
- `Admin_Stock` is expected to have one row per product. If there are several, the first row read is used.
