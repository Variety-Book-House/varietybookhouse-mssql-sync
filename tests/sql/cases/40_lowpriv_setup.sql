-- Create a low-privilege "billing" login: SELECT/UPDATE only on the two tables, not dbo, not db_owner.
-- The password comes from the sqlcmd variable BillingPw (environment), never from this file.
DECLARE @sql nvarchar(500), @ok bit;
IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_test_billing') DROP USER vbh_test_billing;
IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_test_billing') DROP LOGIN vbh_test_billing;
SET @sql = N'CREATE LOGIN vbh_test_billing WITH PASSWORD = N''$(BillingPw)'', CHECK_POLICY = OFF, DEFAULT_DATABASE = ' + QUOTENAME(DB_NAME());
EXEC (@sql);
CREATE USER vbh_test_billing FOR LOGIN vbh_test_billing;
GRANT SELECT, UPDATE ON OBJECT::dbo.Product_Info TO vbh_test_billing;
GRANT SELECT, UPDATE ON OBJECT::dbo.Admin_Stock  TO vbh_test_billing;

DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000501;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000501;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000501, 'LOWPRIV', 'BLP', 100);
INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty) VALUES (9000000501, 9000000501, '10');
EXEC #drain;                 -- queue empty, flag armed
DELETE FROM dbo.VBH_Change_Log;

SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'vbh_test_billing') THEN 1 ELSE 0 END;
EXEC #chk N'lowpriv: test login and user created', @ok;
