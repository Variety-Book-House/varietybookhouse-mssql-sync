DECLARE @ok bit;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = -777 AND Attempts = 2) THEN 1 ELSE 0 END;
EXEC #chk N'idempotency: second install kept existing log rows', @ok;
SET @ok = CASE WHEN (SELECT Pending FROM dbo.VBH_Sync_State WHERE Id = 1) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'idempotency: second install kept the flag table state', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM sys.triggers WHERE name LIKE N'trg[_]VBH%') = 2
               AND (SELECT COUNT(*) FROM sys.service_queues WHERE name = N'VBH_Sync_Queue') = 1
               AND (SELECT COUNT(*) FROM sys.services WHERE name = N'//VBH/Sync/Service') = 1 THEN 1 ELSE 0 END;
EXEC #chk N'idempotency: still exactly 2 triggers, 1 queue, 1 service', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash WHERE Product_ID = -777 AND Hash = 0xAB) THEN 1 ELSE 0 END;
EXEC #chk N'idempotency: second install kept the stored hashes', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1 AND BaselineAtUtc = '20200102 03:04:05' AND LastReconcileAtUtc = '20200103 04:05:06') THEN 1 ELSE 0 END;
EXEC #chk N'idempotency: second install kept BaselineAtUtc and LastReconcileAtUtc', @ok;
DELETE FROM dbo.VBH_Sync_Hash WHERE Product_ID = -777;
UPDATE dbo.VBH_Sync_State SET BaselineAtUtc = NULL, LastReconcileAtUtc = NULL WHERE Id = 1;
DELETE FROM dbo.VBH_Change_Log WHERE Product_ID = -777;
EXEC #drain;
