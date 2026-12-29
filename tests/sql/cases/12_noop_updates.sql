-- Updates that change nothing the service syncs must log nothing.
DECLARE @ok bit;
DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000031;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000131;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP, Product_Description) VALUES (9000000031, 'NOOP', 'BNOOP', 50, 'd');
INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty, Category_ID) VALUES (9000000131, 9000000031, '8', 1);
DELETE FROM dbo.VBH_Change_Log;

UPDATE dbo.Product_Info SET Product_Title = 'NOOP' WHERE Product_ID = 9000000031;
UPDATE dbo.Product_Info SET Pro_MRP = 50, Product_Barcode = 'BNOOP' WHERE Product_ID = 9000000031;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'no-op: Product_Info UPDATE to the same values logs nothing', @ok;

UPDATE dbo.Product_Info SET Product_Description = 'different description' WHERE Product_ID = 9000000031;
UPDATE dbo.Product_Info SET Product_Category = 3, Discount = 1 WHERE Product_ID = 9000000031;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'no-op: Product_Info UPDATE of unsynced columns only logs nothing', @ok;

UPDATE dbo.Product_Info SET Product_Title = Product_Title, Product_Description = 'again' WHERE Product_ID = 9000000031;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'no-op: synced column in SET list but value unchanged logs nothing', @ok;

UPDATE dbo.Product_Info SET Product_Title = 'x' WHERE Product_ID = 123456789012;   -- matches no row
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'no-op: UPDATE that matches zero rows logs nothing', @ok;

UPDATE dbo.Admin_Stock SET Qty = '8' WHERE Admin_Stock_ID = 9000000131;
UPDATE dbo.Admin_Stock SET Category_ID = 2 WHERE Admin_Stock_ID = 9000000131;
UPDATE dbo.Admin_Stock SET Offline_Status = 'zzz', Supplier_ID = 7 WHERE Admin_Stock_ID = 9000000131;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'no-op: Admin_Stock same Qty / unsynced columns log nothing', @ok;

DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000031;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000131;
DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;
