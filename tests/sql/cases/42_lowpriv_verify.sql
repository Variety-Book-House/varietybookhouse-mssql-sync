-- Back as sa: were the low-privilege login's changes logged and was the doorbell rung?
DECLARE @ok bit;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000501 AND Source = 'P' AND Op = 'U') THEN 1 ELSE 0 END;
EXEC #chk N'lowpriv: the low-privilege Product_Info UPDATE was logged (P,U)', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000501 AND Source = 'S' AND Op = 'U') THEN 1 ELSE 0 END;
EXEC #chk N'lowpriv: the low-privilege Admin_Stock UPDATE was logged (S,U)', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Sync_Queue WHERE message_type_name = N'//VBH/Sync/Wake') = 1 THEN 1 ELSE 0 END;
EXEC #chk N'lowpriv: the doorbell rang (one wake message) although the caller has no Broker rights', @ok;

DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000501;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000501;
DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;
DROP USER vbh_test_billing;
DROP LOGIN vbh_test_billing;
SET @ok = CASE WHEN NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_test_billing') THEN 1 ELSE 0 END;
EXEC #chk N'lowpriv: test login dropped', @ok;
