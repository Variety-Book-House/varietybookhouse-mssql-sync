/* =====================================================================
   VBH product sync - PREFLIGHT (read-only)
   Run on the store PC BEFORE install.sql. Changes nothing: it only reads
   system views and counts rows. Prints PASS / WARN / FAIL lines.

     sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i preflight.sql

   FAIL = do not install until fixed. WARN = read the line, then decide.
   Exit code is non-zero only if sqlcmd itself errors (-b), not on FAIL;
   look at the SUMMARY line.
   ===================================================================== */
SET NOCOUNT ON;
GO

DECLARE @fail int, @warn int, @pass int;
DECLARE @msg nvarchar(500), @ver nvarchar(32), @major int, @minor int;
DECLARE @n bigint, @n2 bigint, @s nvarchar(300), @s2 nvarchar(300);
DECLARE @dt datetime;
SET @fail = 0; SET @warn = 0; SET @pass = 0;

PRINT N'=== VBH product sync - preflight for database [' + DB_NAME() + N'] on ' + CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) + N' ===';

/* 1. Version and edition ------------------------------------------------- */
SET @ver   = CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(32));
SET @major = CAST(LEFT(@ver, CHARINDEX(N'.', @ver) - 1) AS int);
SET @minor = CAST(SUBSTRING(@ver, CHARINDEX(N'.', @ver) + 1,
                 CHARINDEX(N'.', @ver, CHARINDEX(N'.', @ver) + 1) - CHARINDEX(N'.', @ver) - 1) AS int);
SET @msg = N'SQL Server ' + @ver + N', ' + CAST(SERVERPROPERTY('Edition') AS nvarchar(100))
         + N', ' + CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(30));
IF @major < 10 OR (@major = 10 AND @minor < 50)
BEGIN SET @fail = @fail + 1; PRINT N'FAIL: version - ' + @msg + N' (2008 R2 / 10.50 or later is required for POISON_MESSAGE_HANDLING)'; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: version - ' + @msg; END
PRINT N'      @@VERSION: ' + REPLACE(REPLACE(@@VERSION, CHAR(13), N' '), CHAR(10), N' ');

/* 2. Compatibility level --------------------------------------------------- */
SELECT @n = [compatibility_level] FROM sys.databases WHERE database_id = DB_ID();
IF @n < 90
BEGIN SET @fail = @fail + 1; PRINT N'FAIL: compatibility level ' + CAST(@n AS nvarchar(10)) + N' (need 90 or higher: EXCEPT is used in the triggers)'; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: compatibility level ' + CAST(@n AS nvarchar(10)); END

/* 3. Database state, access mode, updateability --------------------------- */
SELECT @s = state_desc, @s2 = user_access_desc FROM sys.databases WHERE database_id = DB_ID();
IF @s <> N'ONLINE' OR DATABASEPROPERTYEX(DB_NAME(), N'Updateability') <> N'READ_WRITE'
BEGIN SET @fail = @fail + 1; PRINT N'FAIL: database state ' + @s + N' / ' + CAST(DATABASEPROPERTYEX(DB_NAME(), N'Updateability') AS nvarchar(30)) + N' (must be ONLINE and READ_WRITE)'; END
ELSE IF @s2 <> N'MULTI_USER'
BEGIN SET @warn = @warn + 1; PRINT N'WARN: database access mode is ' + @s2 + N' (normally MULTI_USER)'; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: database ONLINE, READ_WRITE, MULTI_USER'; END

/* 4. Service Broker -------------------------------------------------------- */
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 1)
BEGIN SET @pass = @pass + 1; PRINT N'PASS: Service Broker is already enabled'; END
ELSE
BEGIN SET @warn = @warn + 1; PRINT N'WARN: Service Broker is disabled; install.sql will enable it (ENABLE_BROKER needs exclusive access: close billing, see the connection check below)'; END

/* 5. Database owner maps to a login (EXECUTE AS OWNER) ------------------- */
SELECT @s = SUSER_SNAME(owner_sid) FROM sys.databases WHERE database_id = DB_ID();
IF @s IS NULL
BEGIN SET @fail = @fail + 1; PRINT N'FAIL: database owner does not map to a login (SUSER_SNAME(owner_sid) is NULL); fix with ALTER AUTHORIZATION ON DATABASE::[' + DB_NAME() + N'] TO [sa]'; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: database owner is ' + @s; END

/* 6. Permission of the current login --------------------------------------- */
IF IS_SRVROLEMEMBER(N'sysadmin') = 1 OR IS_MEMBER(N'db_owner') = 1
BEGIN SET @pass = @pass + 1; PRINT N'PASS: current login (' + SUSER_SNAME() + N') can install (sysadmin or db_owner)'; END
ELSE
BEGIN SET @fail = @fail + 1; PRINT N'FAIL: current login (' + SUSER_SNAME() + N') is neither sysadmin nor db_owner; install.sql needs ALTER DATABASE and CREATE rights'; END

/* 7. Required tables and columns -------------------------------------------- */
DECLARE @req TABLE (t sysname, c sysname);
INSERT @req (t, c) SELECT N'Product_Info', N'Product_ID' UNION ALL SELECT N'Product_Info', N'Product_Title'
    UNION ALL SELECT N'Product_Info', N'Product_Barcode' UNION ALL SELECT N'Product_Info', N'Pro_MRP'
    UNION ALL SELECT N'Product_Info', N'Product_Type'    UNION ALL SELECT N'Product_Info', N'Publication'
    UNION ALL SELECT N'Product_Info', N'Subject'         UNION ALL SELECT N'Product_Info', N'Author'
    UNION ALL SELECT N'Product_Info', N'Publication_Id'  UNION ALL SELECT N'Product_Info', N'Subjaect_Id'
    UNION ALL SELECT N'Product_Info', N'Author_Id'       UNION ALL SELECT N'Product_Info', N'Product_Visibilty'
    UNION ALL SELECT N'Product_Info', N'OnlineStatus'
    UNION ALL SELECT N'Admin_Stock', N'Admin_Stock_ID'   UNION ALL SELECT N'Admin_Stock', N'Product_ID'
    UNION ALL SELECT N'Admin_Stock', N'Qty'
    UNION ALL SELECT N'Publication_Master', N'Publication_Id' UNION ALL SELECT N'Publication_Master', N'Publication'
    UNION ALL SELECT N'Subjaect_Master', N'Subjaect_Id'  UNION ALL SELECT N'Subjaect_Master', N'Subjaect'
    UNION ALL SELECT N'Author_Master', N'Author_Id'      UNION ALL SELECT N'Author_Master', N'Author';

-- missing tables
SET @s = N'';
SELECT @s = @s + N' dbo.' + x.t FROM (SELECT DISTINCT t FROM @req) x WHERE OBJECT_ID(N'dbo.' + x.t, N'U') IS NULL;
IF @s <> N''
BEGIN SET @fail = @fail + 1; PRINT N'FAIL: required tables missing:' + @s; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: all 5 source tables exist (Product_Info, Admin_Stock, Publication_Master, Subjaect_Master, Author_Master)'; END
-- missing columns (only for tables that exist)
SET @s = N'';
SELECT @s = @s + N' ' + r.t + N'.' + r.c FROM @req r
 WHERE OBJECT_ID(N'dbo.' + r.t, N'U') IS NOT NULL AND COL_LENGTH(N'dbo.' + r.t, r.c) IS NULL;
IF @s <> N''
BEGIN SET @fail = @fail + 1; PRINT N'FAIL: required columns missing:' + @s; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: all required columns exist'; END

/* 8. Row counts (from allocation metadata: cheap, no table scan) ------------ */
SELECT @n  = ISNULL(SUM(row_count), 0) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(N'dbo.Product_Info') AND index_id IN (0, 1);
SELECT @n2 = ISNULL(SUM(row_count), 0) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(N'dbo.Admin_Stock') AND index_id IN (0, 1);
SET @pass = @pass + 1;
PRINT N'PASS: row counts - Product_Info ' + CAST(@n AS nvarchar(20)) + N', Admin_Stock ' + CAST(@n2 AS nvarchar(20));

/* 9. Existing triggers on the two tables ----------------------------------- */
SET @s = N'';
SELECT @s = @s + N' ' + OBJECT_NAME(t.parent_id) + N'.' + t.name + CASE WHEN t.is_disabled = 1 THEN N' (disabled)' ELSE N'' END
  FROM sys.triggers t
 WHERE t.parent_class = 1 AND t.parent_id IN (OBJECT_ID(N'dbo.Product_Info'), OBJECT_ID(N'dbo.Admin_Stock'))
   AND t.name NOT IN (N'trg_VBH_Product_Info_Sync', N'trg_VBH_Admin_Stock_Sync');
IF @s <> N''
BEGIN SET @warn = @warn + 1; PRINT N'WARN: other triggers already exist on the source tables:' + @s + N' (review that they do not conflict)'; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: no other triggers on Product_Info / Admin_Stock'; END

/* 10. Already installed? ------------------------------------------------------ */
IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NOT NULL
BEGIN
    SET @warn = @warn + 1;
    PRINT N'WARN: VBH objects already exist (a previous install). install.sql is idempotent and keeps the log rows.';
    IF OBJECT_ID(N'dbo.VBH_Reconcile', N'P') IS NULL OR OBJECT_ID(N'dbo.VBH_Sync_Hash', N'U') IS NULL
        PRINT N'      note: this is an install from before the nightly reconcile job. install.sql will ADD the reconcile objects (nothing is removed); then re-run create-sync-login.sql and run VbhSync.exe reconcile --baseline once.';
END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: no previous VBH install found'; END

/* 11. Open connections (ENABLE_BROKER needs exclusive access) ---------------- */
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 0)
BEGIN
    SELECT @n = COUNT(*) FROM sys.sysprocesses WHERE dbid = DB_ID() AND spid > 50 AND spid <> @@SPID;
    IF @n > 0
    BEGIN SET @warn = @warn + 1; PRINT N'WARN: ' + CAST(@n AS nvarchar(10)) + N' other user connection(s) to this database right now; ENABLE_BROKER will DISCONNECT them (WITH ROLLBACK IMMEDIATE). Close the billing app everywhere first.'; END
    ELSE
    BEGIN SET @pass = @pass + 1; PRINT N'PASS: no other user connections to this database'; END
END
ELSE
BEGIN
    SELECT @n = COUNT(*) FROM sys.sysprocesses WHERE dbid = DB_ID() AND spid > 50 AND spid <> @@SPID;
    SET @pass = @pass + 1;
    PRINT N'PASS: Broker already on, so no exclusive access is needed (' + CAST(@n AS nvarchar(10)) + N' other connection(s) open)';
END

/* 12. Collation -------------------------------------------------------------------- */
SET @s  = CAST(DATABASEPROPERTYEX(DB_NAME(), N'Collation') AS nvarchar(100));
SET @s2 = CAST(SERVERPROPERTY('Collation') AS nvarchar(100));
IF @s <> @s2
BEGIN SET @warn = @warn + 1; PRINT N'WARN: database collation (' + @s + N') differs from the server collation (' + @s2 + N'); fine for these scripts, but note it for the service'; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: collation ' + @s + N' (database = server)'; END

/* 13. Recovery model and last full backup ---------------------------------------- */
SELECT @s = recovery_model_desc FROM sys.databases WHERE database_id = DB_ID();
SELECT @dt = MAX(backup_finish_date) FROM msdb.dbo.backupset WHERE database_name = DB_NAME() AND type = 'D';
IF @dt IS NULL
BEGIN SET @warn = @warn + 1; PRINT N'WARN: no full backup of this database found in msdb (recovery model ' + @s + N'); take one before installing'; END
ELSE IF @dt < DATEADD(HOUR, -24, GETDATE())
BEGIN SET @warn = @warn + 1; PRINT N'WARN: last full backup was ' + CONVERT(nvarchar(19), @dt, 120) + N' (more than 24 h ago; recovery model ' + @s + N'); take a fresh one before installing'; END
ELSE
BEGIN SET @pass = @pass + 1; PRINT N'PASS: last full backup ' + CONVERT(nvarchar(19), @dt, 120) + N' (recovery model ' + @s + N')'; END
IF @s = N'FULL' AND NOT EXISTS (SELECT 1 FROM msdb.dbo.backupset WHERE database_name = DB_NAME() AND type = 'L' AND backup_finish_date > DATEADD(DAY, -7, GETDATE()))
    PRINT N'      note: recovery model is FULL and no log backup was found in the last 7 days; the log file may grow (not caused by this install)';

PRINT N'=== SUMMARY: ' + CAST(@fail AS nvarchar(10)) + N' FAIL, ' + CAST(@warn AS nvarchar(10)) + N' WARN, ' + CAST(@pass AS nvarchar(10)) + N' PASS ===';
IF @fail > 0 PRINT N'RESULT: FAIL - do not run install.sql yet.';
ELSE IF @warn > 0 PRINT N'RESULT: WARN - read the WARN lines above, then continue if they are understood.';
ELSE PRINT N'RESULT: PASS - ready to install.';
GO
