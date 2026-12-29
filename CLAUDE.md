# CLAUDE.md

Windows service that pushes product and stock changes from the store's SQL Server 2008 R2 billing database to the website route `POST /api/sync/products`. See `README.md` for the design and `docs/CONTRACT.md` for the HTTP contract.

## Layout

- `src/Vbh.Sync.Core` (netstandard2.0): config and secrets, `PayloadBuilder`, `SyncEngine`, `SyncLoop`, `Backoff`, `HttpSyncApi`, logging, interfaces. No SQL, no Windows APIs.
- `src/Vbh.Sync.Data` (netstandard2.0, System.Data.SqlClient): `SqlChangeStore`, `BrokerListener`.
- `src/Vbh.Sync.Service` (net48 exe `VbhSync.exe`): CLI modes, `ServiceBase`, DPAPI, Event Log, `sc.exe` install. It compiles on macOS but runs only on Windows.
- `tests/Vbh.Sync.Core.Tests`: xUnit with in-memory fakes, no database.
- `tests/Vbh.Sync.Integration.Tests`: real SQL against a scratch database. Skipped unless `VBH_SYNC_TEST_CONN` is set.
- `sql/` and `tests/sql/`: the T-SQL install scripts and their test runner.

## Commands

```sh
dotnet build VbhSync.sln -c Release
dotnet test tests/Vbh.Sync.Core.Tests -c Release
VBH_SYNC_TEST_CONN="Server=127.0.0.1,14330;User Id=sa;Password=...;TrustServerCertificate=true;Encrypt=false" \
  dotnet test tests/Vbh.Sync.Integration.Tests -c Release
./scripts/publish.sh          # dist/VbhSync-<version>.zip
```

## Rules

- **All T-SQL must run on SQL Server 2008 R2.** Do not use THROW, IIF, CONCAT, FORMAT, TRY_CAST/TRY_CONVERT, STRING_AGG, OFFSET/FETCH, multi-row `VALUES`, `CREATE OR ALTER`, `DROP ... IF EXISTS`, or `sequence`. The local Docker server is 2022 and accepts all of these, so a passing test does not prove 2008 R2 compatibility.
- `Product_Info`, `Admin_Stock` and the `*_Master` tables are heaps with no indexes. Use one set-based query per cycle and no per-row subqueries.
- **Never log secrets:** no API key, no SQL password, no connection string, no request or response bodies. Log counts, ids and the website's short `error` text only.
- **Never touch a real database from tests.** Integration tests restore their own uniquely named scratch database from the `.bak` and drop it afterwards. Never point `VBH_SYNC_TEST_CONN` at the store PC or any shared server. Never commit `sync.config.json` (it is gitignored).
- The log table is the source of truth and Service Broker only rings a doorbell. Delete log rows only by `LogId`, and only after the website has answered.
- Keep `docs/CONTRACT.md`, `HttpSyncApi.Interpret` and `SyncEngine` in step with the website route.
- Core and Data target netstandard2.0, so do not use APIs added after it. Service code must compile against .NET Framework 4.8.
