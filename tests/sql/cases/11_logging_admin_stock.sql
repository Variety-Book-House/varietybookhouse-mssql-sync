-- Admin_Stock: insert / update / delete / multi-row log the right (Source, Op).
DECLARE @ok bit;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID BETWEEN 9000000101 AND 9000000120;
DELETE FROM dbo.VBH_Change_Log;

INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty) VALUES (9000000101, 9000000101, '5');
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000101 AND Source = 'S' AND Op = 'I') THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock single-row INSERT logs (S,I)', @ok;

DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Admin_Stock SET Qty = '4' WHERE Admin_Stock_ID = 9000000101;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000101 AND Source = 'S' AND Op = 'U') THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock single-row UPDATE (Qty) logs (S,U)', @ok;

-- NULL qty both ways
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Admin_Stock SET Qty = NULL WHERE Admin_Stock_ID = 9000000101;
UPDATE dbo.Admin_Stock SET Qty = '3' WHERE Admin_Stock_ID = 9000000101;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000101 AND Source = 'S' AND Op = 'U') = 2 THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock Qty value->NULL and NULL->value both log (S,U)', @ok;

-- product id moved from one product to another: both are touched
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Admin_Stock SET Product_ID = 9000000199 WHERE Admin_Stock_ID = 9000000101;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000199 AND Source = 'S' AND Op = 'U')
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000101 AND Source = 'S' AND Op = 'U') THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock UPDATE of Product_ID logs (S,U) for both the old and the new product', @ok;

DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000101;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000199 AND Source = 'S' AND Op = 'D') THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock single-row DELETE logs (S,D)', @ok;

-- multi-row
DELETE FROM dbo.VBH_Change_Log;
INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty)
SELECT 9000000102, 9000000102, '1' UNION ALL SELECT 9000000103, 9000000103, '2' UNION ALL SELECT 9000000104, 9000000104, '3';
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'S' AND Op = 'I') = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3 THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock multi-row INSERT logs 3 x (S,I)', @ok;

DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Admin_Stock SET Qty = '9' WHERE Admin_Stock_ID BETWEEN 9000000102 AND 9000000104;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'S' AND Op = 'U') = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3 THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock multi-row UPDATE logs 3 x (S,U)', @ok;

DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID BETWEEN 9000000102 AND 9000000104;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'S' AND Op = 'D') = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3 THEN 1 ELSE 0 END;
EXEC #chk N'Admin_Stock multi-row DELETE logs 3 x (S,D)', @ok;

DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;
