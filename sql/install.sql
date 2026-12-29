/* =====================================================================
   VBH product sync - install script
   Target: SQL Server 2008 R2 (10.50) or later, database compatibility level >= 90.
   Run it IN the billing database, from sqlcmd (it uses sqlcmd directives):

     sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i install.sql

   PREREQUISITES
     1. A fresh, verified full backup of the database (take it first).
     2. The billing application is CLOSED on every PC. ENABLE_BROKER needs
        exclusive access to the database; this script runs it WITH ROLLBACK
        IMMEDIATE, which disconnects any session still open (their open
        transactions are rolled back).
     3. The login running this script can ALTER the database (sysadmin or db owner).
     4. The database owner maps to a real login (EXECUTE AS OWNER needs it).
        The script checks this and stops with a clear message if not.
     Run sql\preflight.sql first; it reports all of this.

   WHAT IT CREATES (all names start with VBH_ / //VBH/ so they are easy to find)
     Service Broker enabled on the database (if it was off)
     dbo.VBH_Change_Log          change log, the source of truth (heap-free, PK on LogId)
                                 Attempts column = failed send attempts counted by the service
     dbo.VBH_Change_Dead         rows the service gave up on (dead letters)
     dbo.VBH_Sync_State          one-row "doorbell already rung" flag (coalescing)
     [//VBH/Sync/Wake]           message type (empty)
     [//VBH/Sync/Contract]       contract
     dbo.VBH_Sync_Queue          queue (POISON_MESSAGE_HANDLING OFF: the queue can never
                                 be auto-disabled by repeated rollbacks)
     [//VBH/Sync/Service]        service
     dbo.VBH_Ring_Doorbell       best-effort wake-up procedure (WITH EXECUTE AS OWNER)
     dbo.trg_VBH_Product_Info_Sync, dbo.trg_VBH_Admin_Stock_Sync   AFTER I/U/D triggers
     GRANT VIEW DEFINITION on dbo.VBH_Change_Log to public (needed by the triggers'
       OBJECT_ID guard when the billing login is not dbo)
   It does NOT modify any existing table, column, index or data.

   BEHAVIOUR GUARANTEES (each proven by tests/sql/run.sh)
     Triggers never raise an error to the billing app: XACT_ABORT OFF, OBJECT_ID
     guard (a missing log table is an uncatchable compile error otherwise), the Broker
     SEND lives in a separate proc, everything else is inside TRY/CATCH.
     If the log insert fails the billing statement still succeeds; the service's
     periodic full reconcile repairs the gap.

   RE-RUNNING: idempotent. Existing tables and their rows are kept; the procedure
     and triggers are dropped and recreated.

   ROLLBACK: run sql\uninstall.sql (drops everything above). It deliberately leaves
     Service Broker enabled; see the comment at the top of that file.
   ===================================================================== */
:on error exit
SET NOCOUNT ON;
GO

/* ---- 0. Safety checks (nothing is changed in this batch) -------------- */
DECLARE @owner sysname, @ver nvarchar(32), @major int, @minor int, @compat int;

SELECT @owner = SUSER_SNAME(owner_sid), @compat = [compatibility_level]
  FROM sys.databases WHERE database_id = DB_ID();

IF @owner IS NULL
    RAISERROR(N'STOP: the owner of this database does not map to a login (SUSER_SNAME(owner_sid) is NULL). dbo.VBH_Ring_Doorbell uses EXECUTE AS OWNER and would fail. Fix it first, e.g. ALTER AUTHORIZATION ON DATABASE::[<db>] TO [sa];', 16, 1);

SET @ver   = CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(32));
SET @major = CAST(LEFT(@ver, CHARINDEX(N'.', @ver) - 1) AS int);
SET @minor = CAST(SUBSTRING(@ver, CHARINDEX(N'.', @ver) + 1,
                 CHARINDEX(N'.', @ver, CHARINDEX(N'.', @ver) + 1) - CHARINDEX(N'.', @ver) - 1) AS int);
IF @major < 10 OR (@major = 10 AND @minor < 50)
    RAISERROR(N'STOP: SQL Server 2008 R2 (10.50) or later is required (POISON_MESSAGE_HANDLING). Found version %s.', 16, 1, @ver);

IF @compat < 90
    RAISERROR(N'STOP: database compatibility level is %d; at least 90 is required.', 16, 1, @compat);

IF DATABASEPROPERTYEX(DB_NAME(), N'Updateability') <> N'READ_WRITE'
    RAISERROR(N'STOP: the database is read-only.', 16, 1);

IF OBJECT_ID(N'dbo.Product_Info', N'U') IS NULL
    RAISERROR(N'STOP: dbo.Product_Info not found. Are you connected to the billing database (-d)?', 16, 1);
IF OBJECT_ID(N'dbo.Admin_Stock', N'U') IS NULL
    RAISERROR(N'STOP: dbo.Admin_Stock not found. Are you connected to the billing database (-d)?', 16, 1);

IF @owner IS NOT NULL
    PRINT N'VBH install: database ' + DB_NAME() + N', owner ' + @owner + N', SQL Server ' + @ver + N', compat ' + CAST(@compat AS nvarchar(10));
GO

/* ---- 1. Service Broker on (needs exclusive DB access) ---------------- */
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 0)
BEGIN
    DECLARE @sql nvarchar(400);
    SET @sql = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE';
    EXEC (@sql);
END
GO
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 0)
    RAISERROR(N'STOP: Service Broker could not be enabled. If the error above says the broker identifier is already in use, run ALTER DATABASE [<db>] SET NEW_BROKER WITH ROLLBACK IMMEDIATE and re-run this script.', 16, 1);
GO

/* ---- 2. Change log (source of truth) ---------------------------------- */
IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NULL
    CREATE TABLE dbo.VBH_Change_Log (
        LogId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_VBH_Change_Log PRIMARY KEY CLUSTERED,
        Product_ID bigint   NOT NULL,
        Source     char(1)  NOT NULL,          -- P = Product_Info, S = Admin_Stock
        Op         char(1)  NOT NULL,          -- I / U / D
        ChangedAt  datetime NOT NULL CONSTRAINT DF_VBH_Change_Log_ChangedAt DEFAULT (GETDATE()),
        Attempts   int      NOT NULL CONSTRAINT DF_VBH_Change_Log_Attempts DEFAULT (0)   -- failed sends, counted by the service
    );
GO
-- Upgrade path for a log table created without Attempts
IF COL_LENGTH(N'dbo.VBH_Change_Log', N'Attempts') IS NULL
    ALTER TABLE dbo.VBH_Change_Log
        ADD Attempts int NOT NULL CONSTRAINT DF_VBH_Change_Log_Attempts DEFAULT (0);
GO

-- The billing login may not be dbo. OBJECT_ID() returns NULL for objects the caller cannot see,
-- which would make the trigger's existence guard silently skip logging (proven with a
-- SELECT/UPDATE-only login). Ownership chaining covers the INSERT itself; this covers the guard.
GRANT VIEW DEFINITION ON OBJECT::dbo.VBH_Change_Log TO public;
GO

/* ---- 3. Dead letters (rows the service gave up on) -------------------- */
IF OBJECT_ID(N'dbo.VBH_Change_Dead', N'U') IS NULL
    CREATE TABLE dbo.VBH_Change_Dead (
        DeadId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_VBH_Change_Dead PRIMARY KEY CLUSTERED,
        LogId      bigint        NOT NULL,
        Product_ID bigint        NOT NULL,
        Source     char(1)       NOT NULL,
        Op         char(1)       NOT NULL,
        ChangedAt  datetime      NOT NULL,
        FailedAt   datetime      NOT NULL CONSTRAINT DF_VBH_Change_Dead_FailedAt DEFAULT (GETDATE()),
        Attempts   int           NOT NULL,
        LastError  nvarchar(400) NULL
    );
GO

/* ---- 4. Doorbell coalescing flag (one row) ---------------------------- */
IF OBJECT_ID(N'dbo.VBH_Sync_State', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.VBH_Sync_State (
        Id      tinyint NOT NULL CONSTRAINT PK_VBH_Sync_State PRIMARY KEY,
        Pending bit     NOT NULL
    );
    INSERT dbo.VBH_Sync_State (Id, Pending) VALUES (1, 0);
END
GO

/* ---- 5. Broker objects ------------------------------------------------ */
IF NOT EXISTS (SELECT 1 FROM sys.service_message_types WHERE name = N'//VBH/Sync/Wake')
    CREATE MESSAGE TYPE [//VBH/Sync/Wake] VALIDATION = EMPTY;
GO
IF NOT EXISTS (SELECT 1 FROM sys.service_contracts WHERE name = N'//VBH/Sync/Contract')
    CREATE CONTRACT [//VBH/Sync/Contract] ([//VBH/Sync/Wake] SENT BY INITIATOR);
GO
IF OBJECT_ID(N'dbo.VBH_Sync_Queue', N'SQ') IS NULL
    -- POISON_MESSAGE_HANDLING exists from 2008 R2. OFF = 5 rollbacks never disable the queue.
    CREATE QUEUE dbo.VBH_Sync_Queue WITH STATUS = ON, RETENTION = OFF, POISON_MESSAGE_HANDLING (STATUS = OFF);
GO
IF NOT EXISTS (SELECT 1 FROM sys.services WHERE name = N'//VBH/Sync/Service')
    CREATE SERVICE [//VBH/Sync/Service] ON QUEUE dbo.VBH_Sync_Queue ([//VBH/Sync/Contract]);
GO

/* ---- 6. Doorbell procedure (best effort, never raises) ---------------- */
IF OBJECT_ID(N'dbo.VBH_Ring_Doorbell', N'P') IS NOT NULL DROP PROCEDURE dbo.VBH_Ring_Doorbell;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
CREATE PROCEDURE dbo.VBH_Ring_Doorbell
WITH EXECUTE AS OWNER          -- caller (billing login) needs no Broker permissions
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;   -- READPAST is illegal under SERIALIZABLE
    DECLARE @h uniqueidentifier;
    BEGIN TRY
        -- Coalesce: only the first writer since the service last reset the flag rings.
        -- READPAST: never wait on another billing transaction that holds the flag row.
        UPDATE dbo.VBH_Sync_State WITH (READPAST, ROWLOCK)
           SET Pending = 1
         WHERE Id = 1 AND Pending = 0;
        IF @@ROWCOUNT = 1
        BEGIN
            BEGIN DIALOG CONVERSATION @h
                FROM SERVICE [//VBH/Sync/Service]
                TO SERVICE   N'//VBH/Sync/Service', N'CURRENT DATABASE'
                ON CONTRACT  [//VBH/Sync/Contract]
                WITH ENCRYPTION = OFF;
            SEND ON CONVERSATION @h MESSAGE TYPE [//VBH/Sync/Wake];
            END CONVERSATION @h;   -- fire-and-forget: receiver ends its side on EndDialog
        END
    END TRY
    BEGIN CATCH
        -- swallow; the log row is already written, the service's timeout drains it
    END CATCH
END
GO

/* ---- 7. Triggers ------------------------------------------------------ */
IF OBJECT_ID(N'dbo.trg_VBH_Product_Info_Sync', N'TR') IS NOT NULL DROP TRIGGER dbo.trg_VBH_Product_Info_Sync;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
CREATE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;        -- triggers default to XACT_ABORT ON; OFF keeps errors statement-level
    -- NB: SET resets @@ROWCOUNT, so test the pseudo-tables instead
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted) RETURN;

    -- A missing table is a deferred-name-resolution (compile) error that TRY/CATCH in the
    -- same scope CANNOT catch (proven: Msg 208 reaches the billing app). Guard it explicitly:
    -- a statement skipped by IF is never compiled.
    IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NULL RETURN;

    -- Cheap exit for UPDATEs whose SET list has no synced column (UPDATE() is per statement).
    IF EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted)
       AND NOT (UPDATE(Product_ID) OR UPDATE(Product_Title) OR UPDATE(Product_Barcode) OR UPDATE(Pro_MRP)
             OR UPDATE(Product_Type) OR UPDATE(Publication) OR UPDATE(Subject) OR UPDATE(Author)
             OR UPDATE(Publication_Id) OR UPDATE(Subjaect_Id) OR UPDATE(Author_Id)
             OR UPDATE(Product_Visibilty) OR UPDATE(OnlineStatus))
        RETURN;

    BEGIN TRY
        INSERT dbo.VBH_Change_Log (Product_ID, Source, Op)
        SELECT x.Product_ID, 'P', MAX(x.Op)
        FROM (
            -- inserts
            SELECT i.Product_ID, 'I' AS Op FROM inserted i
            WHERE i.Product_ID IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM deleted)
            UNION ALL
            -- updates that changed a synced column (NULL-safe compare via EXCEPT)
            SELECT i.Product_ID, 'U' FROM inserted i
            JOIN deleted d ON d.Product_ID = i.Product_ID
            WHERE EXISTS (SELECT i.Product_Title, i.Product_Barcode, i.Pro_MRP, i.Product_Type,
                                 i.Publication, i.Subject, i.Author,
                                 i.Publication_Id, i.Subjaect_Id, i.Author_Id,
                                 i.Product_Visibilty, i.OnlineStatus
                          EXCEPT
                          SELECT d.Product_Title, d.Product_Barcode, d.Pro_MRP, d.Product_Type,
                                 d.Publication, d.Subject, d.Author,
                                 d.Publication_Id, d.Subjaect_Id, d.Author_Id,
                                 d.Product_Visibilty, d.OnlineStatus)
            UNION ALL
            -- deletes, and the old id when an UPDATE changed Product_ID itself
            SELECT d.Product_ID, 'D' FROM deleted d
            WHERE d.Product_ID IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM inserted i WHERE i.Product_ID = d.Product_ID)
            UNION ALL
            SELECT i.Product_ID, 'I' FROM inserted i
            WHERE i.Product_ID IS NOT NULL AND EXISTS (SELECT 1 FROM deleted)
              AND NOT EXISTS (SELECT 1 FROM deleted d WHERE d.Product_ID = i.Product_ID)
        ) x
        GROUP BY x.Product_ID;

        IF @@ROWCOUNT > 0 EXEC dbo.VBH_Ring_Doorbell;
    END TRY
    BEGIN CATCH
        -- never break billing; a periodic full reconcile in the service covers lost log rows
    END CATCH
END
GO

IF OBJECT_ID(N'dbo.trg_VBH_Admin_Stock_Sync', N'TR') IS NOT NULL DROP TRIGGER dbo.trg_VBH_Admin_Stock_Sync;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
CREATE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted) RETURN;

    IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NULL RETURN;   -- see note in Product_Info trigger
    IF EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted)
       AND NOT (UPDATE(Product_ID) OR UPDATE(Qty) OR UPDATE(Admin_Stock_ID))
        RETURN;

    BEGIN TRY
        INSERT dbo.VBH_Change_Log (Product_ID, Source, Op)
        SELECT x.Product_ID, 'S', MAX(x.Op)
        FROM (
            SELECT i.Product_ID, 'I' AS Op FROM inserted i
            WHERE i.Product_ID IS NOT NULL AND NOT EXISTS (SELECT 1 FROM deleted)
            UNION ALL
            SELECT i.Product_ID, 'U' FROM inserted i
            JOIN deleted d ON d.Admin_Stock_ID = i.Admin_Stock_ID   -- Admin_Stock_ID is unique in the data, not enforced
            WHERE EXISTS (SELECT i.Product_ID, i.Qty EXCEPT SELECT d.Product_ID, d.Qty)
            UNION ALL
            SELECT d.Product_ID, 'U' FROM deleted d
            JOIN inserted i ON i.Admin_Stock_ID = d.Admin_Stock_ID
            WHERE ISNULL(d.Product_ID, -1) <> ISNULL(i.Product_ID, -1) AND d.Product_ID IS NOT NULL
            UNION ALL
            SELECT d.Product_ID, 'D' FROM deleted d
            WHERE d.Product_ID IS NOT NULL AND NOT EXISTS (SELECT 1 FROM inserted)
        ) x
        GROUP BY x.Product_ID;

        IF @@ROWCOUNT > 0 EXEC dbo.VBH_Ring_Doorbell;
    END TRY
    BEGIN CATCH
        -- never break billing (see above)
    END CATCH
END
GO

/* ---- 8. Final verification: every object must exist ------------------- */
DECLARE @missing nvarchar(1000);
SET @missing = N'';
IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NULL         SET @missing = @missing + N' VBH_Change_Log';
IF OBJECT_ID(N'dbo.VBH_Change_Dead', N'U') IS NULL        SET @missing = @missing + N' VBH_Change_Dead';
IF OBJECT_ID(N'dbo.VBH_Sync_State', N'U') IS NULL         SET @missing = @missing + N' VBH_Sync_State';
IF OBJECT_ID(N'dbo.VBH_Sync_Queue', N'SQ') IS NULL        SET @missing = @missing + N' VBH_Sync_Queue';
IF OBJECT_ID(N'dbo.VBH_Ring_Doorbell', N'P') IS NULL      SET @missing = @missing + N' VBH_Ring_Doorbell';
IF OBJECT_ID(N'dbo.trg_VBH_Product_Info_Sync', N'TR') IS NULL SET @missing = @missing + N' trg_VBH_Product_Info_Sync';
IF OBJECT_ID(N'dbo.trg_VBH_Admin_Stock_Sync', N'TR') IS NULL  SET @missing = @missing + N' trg_VBH_Admin_Stock_Sync';
IF NOT EXISTS (SELECT 1 FROM sys.services WHERE name = N'//VBH/Sync/Service') SET @missing = @missing + N' service';
IF @missing <> N''
    RAISERROR(N'STOP: install incomplete, missing:%s', 16, 1, @missing);
ELSE
    PRINT N'VBH install OK: change log, dead letters, doorbell, queue, service and 2 triggers are in place.';
GO
