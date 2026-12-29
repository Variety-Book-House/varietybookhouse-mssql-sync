# SQL scripts for the product sync

These scripts add a change log to the billing database so the Windows service can mirror product changes to the website. They are written for SQL Server 2008 R2 (10.50) or later and run with `sqlcmd` only (they use `:on error exit` and `$(variable)`).

| File | What it does |
| --- | --- |
| `preflight.sql` | Read-only checks. Prints PASS / WARN / FAIL. Run first. |
| `install.sql` | Enables Service Broker, creates the log, dead-letter and flag tables, the queue and service, the doorbell procedure and two triggers. Idempotent. |
| `create-sync-login.sql` | Creates the least-privilege login `vbh_sync` for the service. Needs the password as `SyncPassword`. Idempotent. |
| `drop-sync-login.sql` | Removes `vbh_sync` and every grant it had. Idempotent. |
| `uninstall.sql` | Removes everything `install.sql` created. Idempotent. |

Replace `<server>` with the SQL Server instance name (for example `.` or `.\SQLEXPRESS` or `VARIETYBOOK-PC`) and run from this folder. `-E` uses your Windows login, which must be a sysadmin (or the database owner). The database is `Variety_Book_House_DB_New`. `-b` makes sqlcmd stop with a non-zero exit code on any error.

## Order of operations on the store PC

1. **Preflight** (changes nothing):

   ```bat
   sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i preflight.sql
   ```

   Fix every `FAIL`. Read every `WARN` (a disabled Broker and a missing recent backup are expected at this point). The last line says `RESULT: PASS`, `WARN` or `FAIL`.

2. **Take a full backup** and keep it until the sync has run fine for a while:

   ```bat
   sqlcmd -S <server> -E -b -Q "BACKUP DATABASE [Variety_Book_House_DB_New] TO DISK = N'C:\VBH_Backups\VBH_before_sync.bak' WITH INIT, CHECKSUM"
   sqlcmd -S <server> -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'C:\VBH_Backups\VBH_before_sync.bak' WITH CHECKSUM"
   ```

   Create the folder first. Use any folder you like.

3. **Close the billing app on every PC.** `install.sql` enables Service Broker with `ENABLE_BROKER ... WITH ROLLBACK IMMEDIATE`. Enabling Broker needs exclusive access to the database, so SQL Server **disconnects every other session and rolls back its open transaction**. Nobody should be mid-bill. Run the preflight again: it counts other connections and warns if there are any.

4. **Install** (the first run enables Broker and creates everything; take about a minute):

   ```bat
   sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i install.sql
   ```

   It ends with `VBH install OK`. It stops early with a `STOP:` message if the database owner does not map to a login, the SQL Server version is too old, or Broker cannot be enabled. Nothing is changed in that case apart from the objects already created above the failing step; re-running is safe.

   If it says the Broker identifier is already in use, the database is a restored copy of a database that is still online on the same instance. Run `ALTER DATABASE [Variety_Book_House_DB_New] SET NEW_BROKER WITH ROLLBACK IMMEDIATE;` once and run the installer again.

5. **Create the service login.** Pick a password of 12 or more characters with no single quote, and keep it for the service configuration. Prefer the environment variable so the password stays out of the process list:

   ```bat
   set SyncPassword=<password>
   sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i create-sync-login.sql
   ```

   (Alternative: `-v SyncPassword="<password>"` on the sqlcmd line.) The script refuses to run without the variable or with fewer than 12 characters. Re-running it resets the password.

6. **Verify.** Billing can be reopened now.

   ```bat
   sqlcmd -S <server> -E -d Variety_Book_House_DB_New -W -Q "SELECT name, is_disabled FROM sys.triggers WHERE name LIKE 'trg_VBH%'; SELECT is_broker_enabled FROM sys.databases WHERE name = DB_NAME(); SELECT is_receive_enabled, is_enqueue_enabled FROM sys.service_queues WHERE name = 'VBH_Sync_Queue'"
   ```

   Both triggers must show `is_disabled = 0`, `is_broker_enabled = 1` and the queue `1 | 1`. Then make one harmless edit in billing (for example change and change back a product's price) and look at the log:

   ```bat
   sqlcmd -S <server> -E -d Variety_Book_House_DB_New -W -Q "SELECT TOP 10 * FROM dbo.VBH_Change_Log ORDER BY LogId DESC; SELECT COUNT(*) AS dead_letters FROM dbo.VBH_Change_Dead"
   ```

   Rows appear with `Source` `P` (Product_Info) or `S` (Admin_Stock) and `Op` `I`, `U` or `D`. Once the service runs, the log drains to empty; `VBH_Change_Dead` holds rows the website rejected repeatedly (`LastError` says why).

## Uninstall

Stop the service first (`sc stop VbhProductSync`), then:

```bat
sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i drop-sync-login.sql
sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i uninstall.sql
```

`uninstall.sql` drops the triggers first (billing stops writing to the log immediately), then the procedure, open Broker conversations, service, queue, contract, message type and the three `VBH_*` tables. It never touches `Product_Info`, `Admin_Stock` or any other billing object. Running it twice is harmless. It deliberately leaves Service Broker enabled: turning it off needs exclusive access again, would disconnect billing, and an enabled Broker with no queue does nothing. If you want it off anyway, close billing and run `ALTER DATABASE [Variety_Book_House_DB_New] SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE;`.

If anything goes wrong during install, uninstall and, as a last resort, restore the backup from step 2.

## What ENABLE_BROKER does to open connections

`ALTER DATABASE ... SET ENABLE_BROKER` cannot complete while other sessions use the database. The installer adds `WITH ROLLBACK IMMEDIATE`, so SQL Server ends those sessions at once and rolls back whatever they had not committed. The billing app will show a connection error on any PC that was left open. That is why billing must be closed first. If Broker is already enabled (a re-run, or after a restore that kept it on), no exclusive access is needed and nothing is disconnected. A restore of a backup turns Broker off again: the service logs a warning and you re-run `install.sql` (it is idempotent and keeps the log).

## Behaviour guarantees

- The triggers never raise an error to the billing app and never block it for more than the cost of one small insert. If the log table, flag table, doorbell procedure, queue, service or Broker itself is missing or broken, the billing statement still succeeds; the change is just not logged (log table problems) or not announced (the service then finds it within its 5 minute timeout).
- A rolled-back billing transaction leaves no log row.
- Updates that change none of the synced columns, and updates that write the same value, log nothing.
- Thousands of changes in a row ring the doorbell once (a one-row flag coalesces them).
- The logged columns are the final-scope ones plus a few the plan's first draft also watched: `Product_Title`, `Product_Barcode`, `Pro_MRP`, `Publication`/`Publication_Id`, `Subject`/`Subjaect_Id`, `Author`/`Author_Id`, `Product_Type`, `Product_Visibilty`, `OnlineStatus`, and for `Admin_Stock` the `Qty` and `Product_ID`. Logging a few extra changes is harmless; the service decides what to send.

## Known blind spots

The triggers only see ordinary `INSERT`, `UPDATE` and `DELETE` statements. These bypass them and log nothing:

- `TRUNCATE TABLE Product_Info` or `Admin_Stock`.
- `BULK INSERT`, `bcp` or `SqlBulkCopy` without the `FIRE_TRIGGERS` option.
- A disabled trigger (`DISABLE TRIGGER`, or `ALTER TABLE ... DISABLE TRIGGER`), or anyone dropping and re-creating the table without the triggers (for example a billing-software upgrade script).
- Edits to the master tables (`Publication_Master`, `Subjaect_Master`, `Author_Master`): renaming a publisher does not log the products that use it.
- Restoring an older backup over the database (rows come back without the log knowing; Broker also turns off).

The service's periodic full reconcile (`--reconcile`, nightly) compares every row with its last snapshot and catches all of these. To see whether the triggers are still enabled at any time: `SELECT name, is_disabled FROM sys.triggers WHERE name LIKE 'trg_VBH%'`.

## Permissions of `vbh_sync`

Only: `SELECT` on `Product_Info`, `Admin_Stock`, `Publication_Master`, `Subjaect_Master`, `Author_Master`; `SELECT`, `UPDATE`, `DELETE` on `VBH_Change_Log`; `INSERT` on `VBH_Change_Dead`; `SELECT`, `UPDATE` on `VBH_Sync_State`; `RECEIVE` and `ALTER` on `VBH_Sync_Queue`. It cannot change any billing data, read the dead letters, insert into the log or alter the schema. The tests assert each of these.

## Tests

`tests/sql/run.sh` restores a scratch database from the billing backup into a local SQL Server container, runs every script above and about 180 assertions (logging, no-ops, rollback, coalescing, failure isolation, a low-privilege billing login, the `vbh_sync` permissions, uninstall leaving nothing behind), then drops the scratch database. `tests/sql/lint-2008.sh` greps the scripts for syntax that does not exist on SQL Server 2008 R2. The container runs SQL Server 2022, so **the scripts have been linted for 2008 R2 but never executed on it**: rehearse `install.sql` on a copy of the live database (or a 2008 R2 instance) before the real install.
