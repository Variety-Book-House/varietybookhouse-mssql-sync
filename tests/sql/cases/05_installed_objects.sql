-- Every object install.sql promises exists and has the intended settings.
DECLARE @ok bit, @n int;

SET @ok = CASE WHEN OBJECT_ID(N'dbo.VBH_Change_Log', N'U') IS NOT NULL
               AND OBJECT_ID(N'dbo.VBH_Change_Dead', N'U') IS NOT NULL
               AND OBJECT_ID(N'dbo.VBH_Sync_State', N'U') IS NOT NULL THEN 1 ELSE 0 END;
EXEC #chk N'install: 3 tables exist', @ok;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 1) THEN 1 ELSE 0 END;
EXEC #chk N'install: Service Broker enabled', @ok;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.service_message_types WHERE name = N'//VBH/Sync/Wake')
               AND EXISTS (SELECT 1 FROM sys.service_contracts WHERE name = N'//VBH/Sync/Contract')
               AND EXISTS (SELECT 1 FROM sys.services WHERE name = N'//VBH/Sync/Service')
               AND OBJECT_ID(N'dbo.VBH_Sync_Queue', N'SQ') IS NOT NULL THEN 1 ELSE 0 END;
EXEC #chk N'install: message type, contract, service and queue exist', @ok;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.service_queues WHERE name = N'VBH_Sync_Queue'
                              AND is_receive_enabled = 1 AND is_enqueue_enabled = 1
                              AND is_poison_message_handling_enabled = 0) THEN 1 ELSE 0 END;
EXEC #chk N'install: queue is ON with POISON_MESSAGE_HANDLING OFF', @ok;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.VBH_Ring_Doorbell')
                              AND execute_as_principal_id = -2) THEN 1 ELSE 0 END;
EXEC #chk N'install: doorbell proc runs WITH EXECUTE AS OWNER', @ok;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.triggers WHERE name = N'trg_VBH_Product_Info_Sync'
                              AND parent_id = OBJECT_ID(N'dbo.Product_Info') AND is_disabled = 0)
               AND EXISTS (SELECT 1 FROM sys.triggers WHERE name = N'trg_VBH_Admin_Stock_Sync'
                              AND parent_id = OBJECT_ID(N'dbo.Admin_Stock') AND is_disabled = 0) THEN 1 ELSE 0 END;
EXEC #chk N'install: both triggers exist, on the right tables, enabled', @ok;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.database_permissions
                             WHERE class = 1 AND major_id = OBJECT_ID(N'dbo.VBH_Change_Log')
                               AND permission_name = N'VIEW DEFINITION' AND state = 'G'
                               AND grantee_principal_id = DATABASE_PRINCIPAL_ID(N'public')) THEN 1 ELSE 0 END;
EXEC #chk N'install: VIEW DEFINITION on the log granted to public', @ok;

SET @ok = CASE WHEN COL_LENGTH(N'dbo.VBH_Change_Log', N'Attempts') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Log', N'LogId') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Log', N'Product_ID') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Log', N'Source') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Log', N'Op') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Log', N'ChangedAt') IS NOT NULL THEN 1 ELSE 0 END;
EXEC #chk N'install: log table has LogId, Product_ID, Source, Op, ChangedAt, Attempts', @ok;

INSERT dbo.VBH_Change_Log (Product_ID, Source, Op) SELECT -1, 'P', 'I';
SELECT @n = Attempts FROM dbo.VBH_Change_Log WHERE Product_ID = -1;
DELETE FROM dbo.VBH_Change_Log WHERE Product_ID = -1;
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;
EXEC #chk N'install: Attempts defaults to 0', @ok;

SET @ok = CASE WHEN COL_LENGTH(N'dbo.VBH_Change_Dead', N'DeadId') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'LogId') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'Product_ID') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'Source') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'Op') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'ChangedAt') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'FailedAt') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'Attempts') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Change_Dead', N'LastError') = 800   -- nvarchar(400)
               AND COLUMNPROPERTY(OBJECT_ID(N'dbo.VBH_Change_Dead'), N'DeadId', 'IsIdentity') = 1 THEN 1 ELSE 0 END;
EXEC #chk N'install: dead-letter table has the specified columns (DeadId identity, LastError nvarchar(400))', @ok;

INSERT dbo.VBH_Change_Dead (LogId, Product_ID, Source, Op, ChangedAt, Attempts, LastError)
SELECT 1, -1, 'P', 'U', GETDATE(), 3, N'x';
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Dead WHERE Product_ID = -1 AND FailedAt IS NOT NULL) THEN 1 ELSE 0 END;
DELETE FROM dbo.VBH_Change_Dead WHERE Product_ID = -1;
EXEC #chk N'install: dead-letter FailedAt defaults to now', @ok;

SELECT @n = COUNT(*) FROM dbo.VBH_Sync_State;
SET @ok = CASE WHEN @n = 1 THEN 1 ELSE 0 END;
EXEC #chk N'install: flag table has exactly one row (even after a second install)', @ok;

-- reconcile objects (nightly reconcile job)
SET @ok = CASE WHEN OBJECT_ID(N'dbo.VBH_Sync_Hash', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.VBH_Product_Hash', N'V') IS NOT NULL
               AND OBJECT_ID(N'dbo.VBH_Reconcile', N'P') IS NOT NULL THEN 1 ELSE 0 END;
EXEC #chk N'install: VBH_Sync_Hash table, VBH_Product_Hash view and VBH_Reconcile procedure exist', @ok;

SET @ok = CASE WHEN COL_LENGTH(N'dbo.VBH_Sync_Hash', N'Product_ID') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Sync_Hash', N'Hash') = 20
               AND COL_LENGTH(N'dbo.VBH_Sync_Hash', N'SyncedAtUtc') IS NOT NULL
               AND EXISTS (SELECT 1 FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.VBH_Sync_Hash') AND type = 'PK') THEN 1 ELSE 0 END;
EXEC #chk N'install: hash table has Product_ID (PK), Hash varbinary(20) and SyncedAtUtc', @ok;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.VBH_Reconcile')
                              AND execute_as_principal_id = -2) THEN 1 ELSE 0 END;
EXEC #chk N'install: reconcile proc runs WITH EXECUTE AS OWNER (so vbh_sync needs no INSERT on the log)', @ok;

SET @ok = CASE WHEN COL_LENGTH(N'dbo.VBH_Sync_State', N'BaselineAtUtc') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Sync_State', N'LastReconcileAtUtc') IS NOT NULL
               AND EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1) THEN 1 ELSE 0 END;
EXEC #chk N'install: state table has BaselineAtUtc and LastReconcileAtUtc', @ok;
