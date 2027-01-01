-- Turn the database back into an install made BEFORE the nightly reconcile job existed:
-- no hash table, view or procedure, and the state table without its two columns. Log rows and
-- the doorbell flag carry data that an upgrade must not lose. run.sh runs install.sql next.
DECLARE @ok bit;
DELETE FROM dbo.VBH_Change_Log;
INSERT dbo.VBH_Change_Log (Product_ID, Source, Op, Attempts) SELECT -888, 'S', 'U', 1;
INSERT dbo.VBH_Change_Dead (LogId, Product_ID, Source, Op, ChangedAt, Attempts, LastError) SELECT 5, -888, 'P', 'U', GETDATE(), 3, N'old dead letter';
UPDATE dbo.VBH_Sync_State SET Pending = 1 WHERE Id = 1;
DROP PROCEDURE dbo.VBH_Reconcile;
DROP VIEW dbo.VBH_Product_Hash;
DROP TABLE dbo.VBH_Sync_Hash;
ALTER TABLE dbo.VBH_Sync_State DROP COLUMN BaselineAtUtc;
ALTER TABLE dbo.VBH_Sync_State DROP COLUMN LastReconcileAtUtc;
SET @ok = CASE WHEN OBJECT_ID(N'dbo.VBH_Reconcile', N'P') IS NULL AND OBJECT_ID(N'dbo.VBH_Sync_Hash', N'U') IS NULL
               AND COL_LENGTH(N'dbo.VBH_Sync_State', N'BaselineAtUtc') IS NULL THEN 1 ELSE 0 END;
EXEC #chk N'upgrade test: database now looks like an install from before the reconcile job', @ok;
