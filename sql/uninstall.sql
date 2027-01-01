/* =====================================================================
   VBH product sync - uninstall script (reverses sql\install.sql)
   Run in the billing database:

     sqlcmd -S <server> -E -d Variety_Book_House_DB_New -b -i uninstall.sql

   Stop the VbhProductSync Windows service first (sc stop VbhProductSync) and,
   if it was created, run drop-sync-login.sql (before or after; order does not matter).

   Drops, in a safe order: triggers, the reconcile and doorbell procedures, the hash view,
   open Broker conversations, service, queue, contract, message type, then the VBH_* tables
   (their grants disappear with them; this includes VBH_Sync_Hash, so the reconcile baseline
   is gone and a reinstall needs a new `VbhSync.exe reconcile --baseline`). Never touches Product_Info, Admin_Stock or any other
   billing object.

   Idempotent: running it on a database that has nothing installed does nothing.

   Service Broker is deliberately NOT disabled. DISABLE_BROKER also needs
   exclusive access, would disconnect the billing app, and Broker being enabled
   is harmless when no service/queue exists. If you really want it off, close
   billing and run: ALTER DATABASE [<db>] SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE;
   ===================================================================== */
:on error exit
SET NOCOUNT ON;
GO

/* ---- 1. Triggers first: billing stops writing to the log immediately --- */
IF OBJECT_ID(N'dbo.trg_VBH_Product_Info_Sync', N'TR') IS NOT NULL DROP TRIGGER dbo.trg_VBH_Product_Info_Sync;
GO
IF OBJECT_ID(N'dbo.trg_VBH_Admin_Stock_Sync', N'TR') IS NOT NULL DROP TRIGGER dbo.trg_VBH_Admin_Stock_Sync;
GO

/* ---- 2. Procedures and the hash view ------------------------------------ */
IF OBJECT_ID(N'dbo.VBH_Reconcile', N'P') IS NOT NULL DROP PROCEDURE dbo.VBH_Reconcile;
GO
IF OBJECT_ID(N'dbo.VBH_Ring_Doorbell', N'P') IS NOT NULL DROP PROCEDURE dbo.VBH_Ring_Doorbell;
GO
IF OBJECT_ID(N'dbo.VBH_Product_Hash', N'V') IS NOT NULL DROP VIEW dbo.VBH_Product_Hash;
GO

/* ---- 3. End every open conversation of our service --------------------- */
-- WITH CLEANUP is acceptable here (and only here): we are removing the service,
-- so there is no peer left to notify.
DECLARE @h uniqueidentifier;
DECLARE vbh_conv CURSOR LOCAL FAST_FORWARD FOR
    SELECT ce.conversation_handle
      FROM sys.conversation_endpoints ce
     WHERE ce.far_service = N'//VBH/Sync/Service';   -- both ends of our local dialogs, even if the service was dropped
OPEN vbh_conv;
FETCH NEXT FROM vbh_conv INTO @h;
WHILE @@FETCH_STATUS = 0
BEGIN
    END CONVERSATION @h WITH CLEANUP;
    FETCH NEXT FROM vbh_conv INTO @h;
END
CLOSE vbh_conv;
DEALLOCATE vbh_conv;
GO

/* ---- 4. Broker objects (service -> queue, contract -> message type) ----- */
IF EXISTS (SELECT 1 FROM sys.services WHERE name = N'//VBH/Sync/Service')
    DROP SERVICE [//VBH/Sync/Service];
GO
IF OBJECT_ID(N'dbo.VBH_Sync_Queue', N'SQ') IS NOT NULL
    DROP QUEUE dbo.VBH_Sync_Queue;
GO
IF EXISTS (SELECT 1 FROM sys.service_contracts WHERE name = N'//VBH/Sync/Contract')
    DROP CONTRACT [//VBH/Sync/Contract];
GO
IF EXISTS (SELECT 1 FROM sys.service_message_types WHERE name = N'//VBH/Sync/Wake')
    DROP MESSAGE TYPE [//VBH/Sync/Wake];
GO

/* ---- 5. Tables (the VIEW DEFINITION grant to public goes with the log) --- */
IF OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NOT NULL DROP TABLE dbo.VBH_Change_Log;
GO
IF OBJECT_ID(N'dbo.VBH_Change_Dead', N'U') IS NOT NULL DROP TABLE dbo.VBH_Change_Dead;
GO
IF OBJECT_ID(N'dbo.VBH_Sync_Hash', N'U') IS NOT NULL DROP TABLE dbo.VBH_Sync_Hash;
GO
IF OBJECT_ID(N'dbo.VBH_Sync_State', N'U') IS NOT NULL DROP TABLE dbo.VBH_Sync_State;
GO

/* ---- 6. Report ---------------------------------------------------------- */
IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_sync')
    PRINT N'NOTE: user vbh_sync still exists in this database; run drop-sync-login.sql to remove it.';
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 1)
    PRINT N'NOTE: Service Broker is still enabled on this database (intentional, harmless).';
PRINT N'VBH uninstall OK: all VBH_* objects removed.';
GO
