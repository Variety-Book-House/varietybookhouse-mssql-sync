# CLAUDE.md

Windows service that pushes product and stock changes from the store's SQL Server 2008 R2 billing database to the website route `POST /api/sync/products`. See `README.md` for the design and `docs/CONTRACT.md` for the HTTP contract. Two modes, `"mode"` in the config: **`polling`** (the default: the billing database is only read with SELECT, state in a local file, nothing installed in billing) and `triggers` (triggers, change log and Service Broker installed by `sql/install.sql`).

## Layout

- `src/Vbh.Sync.Core` (netstandard2.0): config and secrets, `PayloadBuilder`, `SyncEngine`, `SyncLoop`, `ReconcileScheduler`, `Backoff`, `HttpSyncApi`, logging, interfaces. Polling mode: `PollingSyncer` (probe, full pass, diff, baseline, catchup), `PollingLoop`, `PollingChangeStore` (the `IChangeStore` the unchanged `SyncEngine` drives), `PollingState` + `FilePollingStateStore` (binary state file), `PollingSql` (every statement polling mode sends). No SQL drivers, no Windows APIs.
- `src/Vbh.Sync.Data` (netstandard2.0, System.Data.SqlClient): `SqlProductReader` (both modes), `SqlPollingSource` (polling), `SqlChangeStore` (implements `IChangeStore` and `IReconcileStore`, triggers), `BrokerListener` (triggers).
- `src/Vbh.Sync.Service` (net48 exe `VbhSync.exe`): CLI modes, `ServiceBase`, DPAPI, Event Log, `sc.exe` install. It compiles on macOS but runs only on Windows. `PollingCommands` (check, baseline, catchup, --once, --dry-run for polling).
- `tests/Vbh.Sync.Core.Tests`: xUnit with in-memory fakes, no database.
- `tests/Vbh.Sync.Integration.Tests`: real SQL against scratch databases (triggers: drain path and reconcile; polling: read-only login, change detection, the no-change-in-billing snapshot test, hash equals the view). Skipped unless `VBH_SYNC_TEST_CONN` is set; `tests/run-integration.sh` sets it up with a temporary sysadmin login created inside the container.
- `sql/` and `tests/sql/`: the T-SQL scripts (`create-readonly-login.sql` is the only one polling mode uses) and their test runner.

## Commands

```sh
dotnet build VbhSync.sln -c Release
dotnet test tests/Vbh.Sync.Core.Tests -c Release
DOCKER_HOST=unix:///Users/pratulwadhwa/.colima/default/docker.sock tests/run-integration.sh   # temporary sysadmin login made inside the vbh-mssql container
# or: VBH_SYNC_TEST_CONN="Server=127.0.0.1,14330;User Id=<sysadmin>;Password=...;TrustServerCertificate=true;Encrypt=false" dotnet test tests/Vbh.Sync.Integration.Tests -c Release
DOCKER_HOST=... tests/sql/run.sh && tests/sql/lint-2008.sh
./scripts/publish.sh          # dist/VbhSync-<version>.zip
```

## Rules

- **Polling mode must never write to the billing database.** Every statement it sends lives in `PollingSql.cs` (only SQL text there, so `lint-2008.sh` can check it) and is a SELECT plus `SET` options; a unit test rejects write keywords and any table but the five billing tables, and an integration test snapshots the catalogue, the triggers, Service Broker and every user table before and after a full session. The hash is defined once, in `PollingSql.FullHashSelect`, and must stay identical to the body of the view `dbo.VBH_Product_Hash` in `sql/install.sql` (a unit test compares the texts, an integration test the rows): change both together. The state file records a product's hash only when the website answered for it (the answer table is in `docs/CONTRACT.md`); the probe is only an optimisation, the full pass runs at least every `polling.fullScanMinutes`; nothing is sent until a baseline or complete catchup exists. Polling reuses `SyncEngine` through `PollingChangeStore` and must not grow its own copy of the answer handling. The config default is `polling`: a triggers install needs `"mode": "triggers"`.
- **All T-SQL must run on SQL Server 2008 R2.** Do not use THROW, IIF, CONCAT, FORMAT, TRY_CAST/TRY_CONVERT, STRING_AGG, OFFSET/FETCH, multi-row `VALUES`, `CREATE OR ALTER`, `DROP ... IF EXISTS`, or `sequence`. The local Docker server is 2022 and accepts all of these, so a passing test does not prove 2008 R2 compatibility.
- `Product_Info`, `Admin_Stock` and the `*_Master` tables are heaps with no indexes. Use one set-based query per cycle and no per-row subqueries.
- **Never log secrets:** no API key, no SQL password, no connection string, no request or response bodies. Log counts, ids and the website's short `error` text only.
- **Never touch a real database from tests.** Integration tests restore their own uniquely named scratch database from the `.bak` and drop it afterwards. Never point `VBH_SYNC_TEST_CONN` at the store PC or any shared server. Never commit `sync.config.json` (it is gitignored).
- The log table is the source of truth and Service Broker only rings a doorbell. Delete log rows only by `LogId`, and only after the website has answered.
- Keep `docs/CONTRACT.md`, `HttpSyncApi.Interpret` and `SyncEngine` in step with the website route.
- The reconcile and `dbo.VBH_*` rules below apply to triggers mode only.
- **The nightly reconcile is not a second sync path.** `dbo.VBH_Reconcile` only inserts rows into `VBH_Change_Log`; everything else is the normal drain. The hash of a product is defined in exactly one place, the view `dbo.VBH_Product_Hash`; the service records hashes (`MarkSyncedAsync`) and the procedure compares them with that same view, so never compute a hash in C#. Changing the view makes every product differ: document a re-baseline with it. `VBH_Reconcile` and the view are ALTERed, not dropped, by `install.sql` so `vbh_sync`'s grants survive; the procedure is `WITH EXECUTE AS OWNER` because `vbh_sync` must stay unable to insert into the log. Recording hashes must never fail a sync cycle.
- Core and Data target netstandard2.0, so do not use APIs added after it. Service code must compile against .NET Framework 4.8.
