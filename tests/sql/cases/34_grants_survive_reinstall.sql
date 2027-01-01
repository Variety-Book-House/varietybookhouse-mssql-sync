-- install.sql ran again while vbh_sync exists: the grants on the reconcile objects must survive
-- (VBH_Reconcile and VBH_Product_Hash are ALTERed in place, never dropped).
DECLARE @ok bit;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID(N'dbo.VBH_Reconcile')
                              AND permission_name = N'EXECUTE' AND state = 'G' AND grantee_principal_id = DATABASE_PRINCIPAL_ID(N'vbh_sync')) THEN 1 ELSE 0 END;
EXEC #chk N're-install keeps EXECUTE on VBH_Reconcile for vbh_sync', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID(N'dbo.VBH_Product_Hash')
                              AND permission_name = N'SELECT' AND state = 'G' AND grantee_principal_id = DATABASE_PRINCIPAL_ID(N'vbh_sync')) THEN 1 ELSE 0 END;
EXEC #chk N're-install keeps SELECT on VBH_Product_Hash for vbh_sync', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID(N'dbo.VBH_Sync_Hash')
                              AND state = 'G' AND grantee_principal_id = DATABASE_PRINCIPAL_ID(N'vbh_sync')) = 4 THEN 1 ELSE 0 END;
EXEC #chk N're-install keeps SELECT/INSERT/UPDATE/DELETE on VBH_Sync_Hash for vbh_sync', @ok;
