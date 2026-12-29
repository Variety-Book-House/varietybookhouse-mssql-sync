/* =====================================================================
   VBH product sync - removes the [vbh_sync] user and login (reverses create-sync-login.sql)
   Run in the billing database (stop the VbhProductSync service first):

     sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i drop-sync-login.sql

   Revokes every grant, ends any session still using the login, drops the
   database user, then drops the server login. Idempotent.
   ===================================================================== */
:on error exit
SET NOCOUNT ON;
GO

/* ---- 1. Revoke grants (each guarded: the objects may already be gone) ---- */
IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_sync')
BEGIN
    IF OBJECT_ID(N'dbo.Product_Info', N'U') IS NOT NULL       REVOKE SELECT ON OBJECT::dbo.Product_Info FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.Admin_Stock', N'U') IS NOT NULL        REVOKE SELECT ON OBJECT::dbo.Admin_Stock FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.Publication_Master', N'U') IS NOT NULL REVOKE SELECT ON OBJECT::dbo.Publication_Master FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.Subjaect_Master', N'U') IS NOT NULL    REVOKE SELECT ON OBJECT::dbo.Subjaect_Master FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.Author_Master', N'U') IS NOT NULL      REVOKE SELECT ON OBJECT::dbo.Author_Master FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NOT NULL     REVOKE SELECT, UPDATE, DELETE ON OBJECT::dbo.VBH_Change_Log FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.VBH_Change_Dead', N'U') IS NOT NULL    REVOKE INSERT ON OBJECT::dbo.VBH_Change_Dead FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.VBH_Sync_State', N'U') IS NOT NULL     REVOKE SELECT, UPDATE ON OBJECT::dbo.VBH_Sync_State FROM [vbh_sync];
    IF OBJECT_ID(N'dbo.VBH_Sync_Queue', N'SQ') IS NOT NULL
    BEGIN
        REVOKE RECEIVE ON OBJECT::dbo.VBH_Sync_Queue FROM [vbh_sync];
        REVOKE ALTER   ON OBJECT::dbo.VBH_Sync_Queue FROM [vbh_sync];
    END
END
GO

/* ---- 2. End sessions of the login (a login in use cannot be dropped) ----- */
DECLARE @spid int, @sql nvarchar(50);
DECLARE vbh_sess CURSOR LOCAL FAST_FORWARD FOR
    SELECT session_id FROM sys.dm_exec_sessions
     WHERE login_name = N'vbh_sync' AND session_id <> @@SPID;
OPEN vbh_sess;
FETCH NEXT FROM vbh_sess INTO @spid;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'KILL ' + CAST(@spid AS nvarchar(10));
    EXEC (@sql);
    FETCH NEXT FROM vbh_sess INTO @spid;
END
CLOSE vbh_sess;
DEALLOCATE vbh_sess;
GO

/* ---- 3. Drop user, then login ---------------------------------------------- */
IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_sync')
    DROP USER [vbh_sync];
GO
IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_sync')
    DROP LOGIN [vbh_sync];
GO

PRINT N'VBH sync login removed.';
GO
