/* =====================================================================
   VBH product sync - least-privilege login for the Windows service
   Creates SQL login + database user [vbh_sync] with ONLY what the service needs.
   Run in the billing database AFTER install.sql. The password is never stored in
   this file: pass it as the sqlcmd variable SyncPassword.

     sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -v SyncPassword="<password>" -i create-sync-login.sql
   or set an environment variable first (sqlcmd reads it too, and it stays out of the process list):
     set SyncPassword=<password>
     sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i create-sync-login.sql

   The password must be 12+ characters, must not contain a single quote ('), and
   must satisfy the Windows password policy of the PC (CHECK_POLICY = ON).
   It does not expire (CHECK_EXPIRATION = OFF), so the service never locks itself out.

   Permissions granted (and why):
     SELECT  Product_Info, Admin_Stock, Publication_Master, Subjaect_Master, Author_Master
                                    read current rows + names for the logged product ids and
                                    for the periodic full reconcile
     SELECT, UPDATE, DELETE  VBH_Change_Log
                                    read the log, count failed attempts (Attempts), delete rows
                                    once the website answered 2xx
     INSERT  VBH_Change_Dead        move rows that failed permanently
     SELECT, UPDATE  VBH_Sync_State re-arm the doorbell flag (Pending = 0); read when the last
                                    reconcile ran and whether a baseline exists
     SELECT, INSERT, UPDATE, DELETE  VBH_Sync_Hash
                                    record the settled state of a product after the website
                                    answered; `reconcile` housekeeping; an operator may delete
                                    rows to force a re-send of a product
     SELECT  VBH_Product_Hash       the view that defines the hash (read for the product ids
                                    the service just settled)
     EXECUTE VBH_Reconcile          `VbhSync.exe reconcile` and the nightly job. The procedure runs
                                    WITH EXECUTE AS OWNER, so vbh_sync STILL cannot insert into
                                    VBH_Change_Log itself
     RECEIVE VBH_Sync_Queue         WAITFOR (RECEIVE ...) and END CONVERSATION
     ALTER   VBH_Sync_Queue         ALTER QUEUE ... STATUS = ON if it was ever disabled
                                    (also lets it read sys.service_queues.is_receive_enabled)
   Nothing else: no write access to any billing table, no role membership,
   no server-level permission.

   Idempotent: re-running updates the password and re-applies the grants.
   Undo: drop-sync-login.sql.
   ===================================================================== */
:on error exit
SET NOCOUNT ON;
GO

/* ---- 0. install.sql must have been run ---------------------------------- */
IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NULL
   OR OBJECT_ID(N'dbo.VBH_Change_Dead', N'U') IS NULL
   OR OBJECT_ID(N'dbo.VBH_Sync_State', N'U') IS NULL
   OR OBJECT_ID(N'dbo.VBH_Sync_Queue', N'SQ') IS NULL
   OR OBJECT_ID(N'dbo.VBH_Sync_Hash', N'U') IS NULL
   OR OBJECT_ID(N'dbo.VBH_Product_Hash', N'V') IS NULL
   OR OBJECT_ID(N'dbo.VBH_Reconcile', N'P') IS NULL
    RAISERROR(N'STOP: VBH objects not found (or an older install). Run install.sql in this database first.', 16, 1);
IF LEN(N'$(SyncPassword)') < 12
    RAISERROR(N'STOP: SyncPassword must be at least 12 characters.', 16, 1);
GO

/* ---- 1. Server login ----------------------------------------------------- */
DECLARE @sql nvarchar(1000);
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_sync')
BEGIN
    SET @sql = N'CREATE LOGIN [vbh_sync] WITH PASSWORD = N''$(SyncPassword)'', DEFAULT_DATABASE = '
             + QUOTENAME(DB_NAME()) + N', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF';
    EXEC (@sql);
END
ELSE
BEGIN
    SET @sql = N'ALTER LOGIN [vbh_sync] WITH PASSWORD = N''$(SyncPassword)'', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF';
    EXEC (@sql);
    SET @sql = N'ALTER LOGIN [vbh_sync] WITH DEFAULT_DATABASE = ' + QUOTENAME(DB_NAME());
    EXEC (@sql);
END
GO

/* ---- 2. Database user (re-map it if it is orphaned after a restore) ------ */
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_sync')
    CREATE USER [vbh_sync] FOR LOGIN [vbh_sync];
ELSE
    ALTER USER [vbh_sync] WITH LOGIN = [vbh_sync];
GO

/* ---- 3. Grants ------------------------------------------------------------ */
GRANT SELECT ON OBJECT::dbo.Product_Info        TO [vbh_sync];
GRANT SELECT ON OBJECT::dbo.Admin_Stock         TO [vbh_sync];
GRANT SELECT ON OBJECT::dbo.Publication_Master  TO [vbh_sync];
GRANT SELECT ON OBJECT::dbo.Subjaect_Master     TO [vbh_sync];
GRANT SELECT ON OBJECT::dbo.Author_Master       TO [vbh_sync];

GRANT SELECT, UPDATE, DELETE ON OBJECT::dbo.VBH_Change_Log  TO [vbh_sync];
GRANT INSERT                 ON OBJECT::dbo.VBH_Change_Dead TO [vbh_sync];
GRANT SELECT, UPDATE         ON OBJECT::dbo.VBH_Sync_State  TO [vbh_sync];
GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::dbo.VBH_Sync_Hash TO [vbh_sync];
GRANT SELECT                 ON OBJECT::dbo.VBH_Product_Hash TO [vbh_sync];
GRANT EXECUTE                ON OBJECT::dbo.VBH_Reconcile   TO [vbh_sync];

GRANT RECEIVE ON OBJECT::dbo.VBH_Sync_Queue TO [vbh_sync];
GRANT ALTER   ON OBJECT::dbo.VBH_Sync_Queue TO [vbh_sync];
GO

PRINT N'VBH sync login OK: [vbh_sync] created/updated in ' + DB_NAME() + N' with least-privilege grants.';
GO
