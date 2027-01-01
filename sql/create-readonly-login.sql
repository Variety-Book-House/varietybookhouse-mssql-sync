/* =====================================================================
   VBH product sync, POLLING mode - SELECT-only login for the Windows service
   Creates the SQL login and database user [vbh_reader] and grants exactly five SELECTs:
     Product_Info, Admin_Stock, Publication_Master, Subjaect_Master, Author_Master
   Nothing else: no INSERT/UPDATE/DELETE, no role membership, no VBH_* objects, no Service Broker.
   It is the only thing polling mode adds to SQL Server: one login, and one user with five grants in the
   billing database (security metadata; no table, row, trigger, queue, procedure or view).
   If you prefer, skip this file and point sql.connectionString at any existing login that can read
   those five tables (`VbhSync.exe check` warns when the login can also write).

   Run in the billing database. The password is never stored in this file:

     set SyncPassword=<password>
     sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i create-readonly-login.sql

   12+ characters, no single quote ('), Windows password policy applies; it does not expire.
   Idempotent (a re-run resets the password). Undo:
     DROP USER [vbh_reader];  DROP LOGIN [vbh_reader];
   ===================================================================== */
:on error exit
SET NOCOUNT ON;
GO

IF OBJECT_ID(N'dbo.Product_Info', N'U') IS NULL OR OBJECT_ID(N'dbo.Admin_Stock', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Publication_Master', N'U') IS NULL OR OBJECT_ID(N'dbo.Subjaect_Master', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Author_Master', N'U') IS NULL
    RAISERROR(N'STOP: the billing tables were not found. Are you connected to the billing database (-d)?', 16, 1);
IF LEN(N'$(SyncPassword)') < 12
    RAISERROR(N'STOP: SyncPassword must be at least 12 characters.', 16, 1);
GO

DECLARE @sql nvarchar(1000);
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_reader')
BEGIN
    SET @sql = N'CREATE LOGIN [vbh_reader] WITH PASSWORD = N''$(SyncPassword)'', DEFAULT_DATABASE = '
             + QUOTENAME(DB_NAME()) + N', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF';
    EXEC (@sql);
END
ELSE
BEGIN
    SET @sql = N'ALTER LOGIN [vbh_reader] WITH PASSWORD = N''$(SyncPassword)'', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF';
    EXEC (@sql);
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_reader')
    CREATE USER [vbh_reader] FOR LOGIN [vbh_reader];
ELSE
    ALTER USER [vbh_reader] WITH LOGIN = [vbh_reader];
GO

GRANT SELECT ON OBJECT::dbo.Product_Info        TO [vbh_reader];
GRANT SELECT ON OBJECT::dbo.Admin_Stock         TO [vbh_reader];
GRANT SELECT ON OBJECT::dbo.Publication_Master  TO [vbh_reader];
GRANT SELECT ON OBJECT::dbo.Subjaect_Master     TO [vbh_reader];
GRANT SELECT ON OBJECT::dbo.Author_Master       TO [vbh_reader];
GO

PRINT N'VBH read-only login OK: [vbh_reader] has SELECT on the five billing tables in ' + DB_NAME() + N', and nothing else.';
GO
