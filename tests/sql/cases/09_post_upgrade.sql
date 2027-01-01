-- After install.sql ran over the "old" install from 08: new objects are there, old data is intact.
DECLARE @ok bit;
SET @ok = CASE WHEN OBJECT_ID(N'dbo.VBH_Reconcile', N'P') IS NOT NULL AND OBJECT_ID(N'dbo.VBH_Sync_Hash', N'U') IS NOT NULL
               AND OBJECT_ID(N'dbo.VBH_Product_Hash', N'V') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Sync_State', N'BaselineAtUtc') IS NOT NULL
               AND COL_LENGTH(N'dbo.VBH_Sync_State', N'LastReconcileAtUtc') IS NOT NULL THEN 1 ELSE 0 END;
EXEC #chk N'upgrade: install.sql added the reconcile objects and both state columns', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = -888 AND Source = 'S' AND Op = 'U' AND Attempts = 1) THEN 1 ELSE 0 END;
EXEC #chk N'upgrade: existing log rows survived', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Dead WHERE Product_ID = -888 AND LastError = N'old dead letter') THEN 1 ELSE 0 END;
EXEC #chk N'upgrade: existing dead letters survived', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Sync_State) = 1 AND (SELECT Pending FROM dbo.VBH_Sync_State WHERE Id = 1) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'upgrade: the flag row (and its state) survived', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1 AND BaselineAtUtc IS NULL AND LastReconcileAtUtc IS NULL) THEN 1 ELSE 0 END;
EXEC #chk N'upgrade: a fresh upgrade has no baseline (the nightly job stays off until one is taken)', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Sync_Hash) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'upgrade: the hash table starts empty (nothing is enqueued by an upgrade)', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM sys.triggers WHERE name LIKE N'trg[_]VBH%' AND is_disabled = 0) = 2 THEN 1 ELSE 0 END;
EXEC #chk N'upgrade: both triggers present and enabled', @ok;
DELETE FROM dbo.VBH_Change_Log WHERE Product_ID = -888;
DELETE FROM dbo.VBH_Change_Dead WHERE Product_ID = -888;
EXEC #drain;
