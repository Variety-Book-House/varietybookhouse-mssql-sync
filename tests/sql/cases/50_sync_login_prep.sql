-- As sa: prepare 3 log rows and one wake message for the vbh_sync login to work on.
DECLARE @ok bit;
DELETE FROM dbo.Product_Info WHERE Product_ID IN (9000000601, 9000000602, 9000000603);
EXEC #drain;
DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.VBH_Change_Dead;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000601, 'SY1', 'BSY1', 10);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000602, 'SY2', 'BSY2', 20);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000603, 'SY3', 'BSY3', 30);
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Sync_Queue WHERE message_type_name = N'//VBH/Sync/Wake') = 1 THEN 1 ELSE 0 END;
EXEC #chk N'sync login: prepared 3 log rows and 1 wake message', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_sync' AND type = 'S')
               AND EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_sync' AND type = 'S') THEN 1 ELSE 0 END;
EXEC #chk N'sync login: vbh_sync login and user exist', @ok;
SET @ok = CASE WHEN IS_SRVROLEMEMBER(N'sysadmin', N'vbh_sync') = 0
               AND NOT EXISTS (SELECT 1 FROM sys.database_role_members rm
                                 JOIN sys.database_principals u ON u.principal_id = rm.member_principal_id
                                WHERE u.name = N'vbh_sync' AND rm.role_principal_id <> DATABASE_PRINCIPAL_ID(N'public')) THEN 1 ELSE 0 END;
EXEC #chk N'sync login: vbh_sync is in no server role and no database role (besides public)', @ok;
