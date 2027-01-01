-- Plant a sentinel row; run.sh then runs install.sql a second time; 07 checks the row survived.
INSERT dbo.VBH_Change_Log (Product_ID, Source, Op, Attempts) SELECT -777, 'P', 'U', 2;
UPDATE dbo.VBH_Sync_State SET Pending = 1 WHERE Id = 1;
DECLARE @ok bit;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = -777) THEN 1 ELSE 0 END;
EXEC #chk N'idempotency: sentinel row planted before the second install', @ok;
INSERT dbo.VBH_Sync_Hash (Product_ID, Hash) SELECT -777, 0xAB;
UPDATE dbo.VBH_Sync_State SET BaselineAtUtc = '20200102 03:04:05', LastReconcileAtUtc = '20200103 04:05:06' WHERE Id = 1;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash WHERE Product_ID = -777) THEN 1 ELSE 0 END;
EXEC #chk N'idempotency: hash sentinel and baseline planted before the second install', @ok;
