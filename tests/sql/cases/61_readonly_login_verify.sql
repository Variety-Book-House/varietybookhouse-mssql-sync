-- RUNS AS sa after 60_readonly_login_as_login.sql: what the reader holds, and that it left nothing behind.
DECLARE @ok bit, @n int;

SELECT @n = COUNT(*) FROM sys.database_permissions p JOIN sys.database_principals u ON u.principal_id = p.grantee_principal_id
 WHERE u.name = N'vbh_reader' AND p.class = 1 AND p.permission_name = N'SELECT' AND p.state = 'G'
   AND OBJECT_NAME(p.major_id) IN (N'Product_Info', N'Admin_Stock', N'Publication_Master', N'Subjaect_Master', N'Author_Master');
SET @ok = CASE WHEN @n = 5 THEN 1 ELSE 0 END;
EXEC #chk N'reader login: exactly the five SELECT grants', @ok;

SELECT @n = COUNT(*) FROM sys.database_permissions p JOIN sys.database_principals u ON u.principal_id = p.grantee_principal_id
 WHERE u.name = N'vbh_reader' AND p.permission_name <> N'CONNECT' AND NOT (p.class = 1 AND p.permission_name = N'SELECT');
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reader login: no other permission of any kind in the database', @ok;

SELECT @n = COUNT(*) FROM sys.database_role_members m JOIN sys.database_principals u ON u.principal_id = m.member_principal_id WHERE u.name = N'vbh_reader';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reader login: member of no database role', @ok;

SELECT @n = COUNT(*) FROM sys.server_permissions p JOIN sys.server_principals l ON l.principal_id = p.grantee_principal_id
 WHERE l.name = N'vbh_reader' AND p.permission_name <> N'CONNECT SQL';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reader login: no server-level permission beyond CONNECT SQL', @ok;

SELECT @n = COUNT(*) FROM sys.server_role_members m JOIN sys.server_principals l ON l.principal_id = m.member_principal_id WHERE l.name = N'vbh_reader';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reader login: member of no server role', @ok;

SELECT @n = COUNT(*) FROM sys.objects WHERE name LIKE N'VBH[_]%' OR name LIKE N'trg[_]VBH%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;
EXEC #chk N'polling setup: no VBH_ object, trigger or queue exists in the billing database', @ok;

SELECT @n = COUNT(*) FROM sys.triggers WHERE parent_id IN (OBJECT_ID(N'dbo.Product_Info'), OBJECT_ID(N'dbo.Admin_Stock'));
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;
EXEC #chk N'polling setup: no trigger on Product_Info or Admin_Stock', @ok;
