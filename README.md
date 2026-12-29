# VBH Product Sync (`VbhProductSync`)

A small Windows service for the store PC. It runs next to the billing SQL Server (2008 R2) and pushes every **new product** and every **stock change** to the website (`POST /api/sync/products`, Neon `products` table).

Why it is built this way:

- **No polling while idle.** The service blocks in one `WAITFOR (RECEIVE ...)` on a Service Broker queue. A trigger rings this doorbell when billing writes a product or stock row.
- **Billing can never break.** The triggers only append to `dbo.VBH_Change_Log` and ring the doorbell on a best-effort basis (see `sql/install.sql`). If the service is stopped, the log simply grows, and the service catches up on its next start.
- **State-based.** The service sends the *current* row for each changed product, so ten edits become one update.
- **Nothing is lost silently.** Log rows are deleted only after the website answers. Rows that cannot be synced move to `dbo.VBH_Change_Dead`, with the reason.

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
| `src/Vbh.Sync.Core` | netstandard2.0 | config + secret loading, `PayloadBuilder`, `SyncEngine`, `SyncLoop`, `Backoff`, `HttpSyncApi`, logging |
| `src/Vbh.Sync.Data` | netstandard2.0 | `SqlChangeStore`, `BrokerListener` (System.Data.SqlClient, 2008 R2 T-SQL) |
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
  "sync": { "batchSize": 100, "debounceSeconds": 5, "debounceMaxSeconds": 30, "safetyPollMinutes": 5, "maxAttempts": 3, "logReadLimit": 1000 }
}
```

- **Secrets.** `dpapi:<base64>` values come from `VbhSync.exe protect-secret`. They are encrypted with Windows DPAPI (machine scope, so LocalService can read them) and only decrypt **on the PC that created them**. In `connectionString`, only the value of `Password=` (or `PWD=`) is a `dpapi:` token. At startup it is decrypted and put back into the connection string in memory, and the file is never rewritten. `apiKey` is a single token. Plain-text values still work for testing but log a warning.
- `instanceName`: `MSSQLSERVER` for the default instance, otherwise the named instance (for example `SQLEXPRESS`). It sets the service dependency (`MSSQL$SQLEXPRESS`).
- `baseUrl` must be `https://`. `http://` is accepted only for `localhost`.
- `batchSize` is 1 to 200 items per request. `safetyPollMinutes` sets how often the log is drained even if no doorbell rings. `debounceSeconds` sets how long to wait for more changes after a wake, capped at `debounceMaxSeconds`. `maxAttempts` is how many website `error` results are allowed before a row is dead-lettered.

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
6. Verify the setup. Every line should be `PASS`:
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

Uninstall: `VbhSync.exe uninstall`, then `sqlcmd ... -i drop-sync-login.sql` and `sqlcmd ... -i uninstall.sql`.

## Modes

| Command | What it does |
|---|---|
| `VbhSync.exe` (from the SCM) | runs as the Windows service |
| `VbhSync.exe --console` | the same loop in a console window; Ctrl+C stops it |
| `VbhSync.exe --once` | drains the change log until it is empty, then exits |
| `VbhSync.exe --dry-run` | one cycle with `?dryRun=1`, prints the per-status summary, changes nothing |
| `VbhSync.exe check` | PASS/FAIL for config, SQL login, change log access, Broker and queue health, and a website probe |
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
| Log keeps growing, `website unavailable` in the log | internet or website down. The service retries with backoff (5 s doubling to 5 min) and catches up on its own |
| `Service Broker is disabled` warning | usually after a database restore. With billing closed: `ALTER DATABASE [Variety_Book_House_DB_New] SET NEW_BROKER WITH ROLLBACK IMMEDIATE` (or `ENABLE_BROKER`). Sync still runs every `safetyPollMinutes` in the meantime |
| `queue ... was disabled; it has been re-enabled` | the service fixed it itself. It is only a problem if it repeats |
| Could not connect / login failed | mixed-mode auth is off, `vbh_sync` is missing (run `create-sync-login.sql`), or `Server=` is wrong |
| HTTPS fails on Windows 7 | install .NET 4.8 and the Windows TLS 1.2 updates (KB3140245 + the "DefaultSecureProtocols" registry setting) |

## Known limits and TODO

- **TODO: periodic reconcile is NOT implemented.** The plan describes a nightly `--reconcile` that compares every row and enqueues differences. Until it exists, changes made with `TRUNCATE`, `BULK INSERT`/`SqlBulkCopy` without `FIRE_TRIGGERS`, or while a trigger was disabled are **not** synced.
- Windows 7 needs .NET Framework 4.8 and TLS 1.2 support. The service forces TLS 1.2 in code, but the OS must support it.
- Not verified on real hardware yet: the Windows service lifecycle (install, delayed start, recovery), DPAPI, Event Log writes and `sc.exe` install all run only on Windows and were built on macOS. Rehearse on the store PC (or a Windows VM) with `check` and `--dry-run` before going live.
- The SQL was tested on SQL Server 2022 and linted for 2008 R2 syntax. It has not been executed on 2008 R2.
- `Admin_Stock` is expected to have one row per product. If there are several, the first row read is used.
