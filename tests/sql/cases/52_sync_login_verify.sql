-- Back as sa: effects of the vbh_sync session, then cleanup.
DECLARE @ok bit;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID BETWEEN 9000000601 AND 9000000603) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'sync login: its DELETE really removed the log rows', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Dead WHERE Product_ID = 9000000602 AND Attempts = 1 AND LastError = N'HTTP 400 test' AND FailedAt IS NOT NULL) THEN 1 ELSE 0 END;
EXEC #chk N'sync login: the dead-letter row it inserted is there', @ok;
SET @ok = CASE WHEN NOT EXISTS (SELECT 1 FROM dbo.Product_Info WHERE Product_ID = 9000000699)
               AND (SELECT Pro_MRP FROM dbo.Product_Info WHERE Product_ID = 9000000601) = 10 THEN 1 ELSE 0 END;
EXEC #chk N'sync login: Product_Info is unchanged by it', @ok;

DELETE FROM dbo.Product_Info WHERE Product_ID IN (9000000601, 9000000602, 9000000603);
DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.VBH_Change_Dead;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Sync_Hash) > 100000
               AND EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1 AND BaselineAtUtc IS NOT NULL) THEN 1 ELSE 0 END;
EXEC #chk N'sync login: its baseline really wrote the hash table and the state row', @ok;
DELETE FROM dbo.VBH_Sync_Hash;
UPDATE dbo.VBH_Sync_State SET BaselineAtUtc = NULL, LastReconcileAtUtc = NULL;
EXEC #drain;
