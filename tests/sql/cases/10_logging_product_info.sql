-- Product_Info: insert / update / delete / multi-row log the right (Source, Op).
DECLARE @ok bit, @n int;
DELETE FROM dbo.Product_Info WHERE Product_ID BETWEEN 9000000001 AND 9000000020;
DELETE FROM dbo.VBH_Change_Log;

-- single-row insert
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000001, 'T1', 'B1', 100);
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000001 AND Source = 'P' AND Op = 'I') THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info single-row INSERT logs (P,I)', @ok;

-- single-row update of a synced column
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Product_Info SET Product_Title = 'T1-changed' WHERE Product_ID = 9000000001;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000001 AND Source = 'P' AND Op = 'U') THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info single-row UPDATE (title) logs (P,U)', @ok;

-- each synced column on its own
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Product_Info SET Product_Barcode = 'B1x' WHERE Product_ID = 9000000001;
UPDATE dbo.Product_Info SET Pro_MRP = 101 WHERE Product_ID = 9000000001;
UPDATE dbo.Product_Info SET Publication_Id = 5 WHERE Product_ID = 9000000001;
UPDATE dbo.Product_Info SET Subjaect_Id = 5 WHERE Product_ID = 9000000001;
UPDATE dbo.Product_Info SET Author_Id = 5 WHERE Product_ID = 9000000001;
UPDATE dbo.Product_Info SET Author = 'Some Author' WHERE Product_ID = 9000000001;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000001 AND Source = 'P' AND Op = 'U') = 6 THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info barcode / MRP / publication id / subject id / author id / author text changes each log (P,U)', @ok;

-- single-row delete
DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000001;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000001 AND Source = 'P' AND Op = 'D') THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info single-row DELETE logs (P,D)', @ok;

-- multi-row insert (one statement, 3 rows)
DELETE FROM dbo.VBH_Change_Log;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP)
SELECT 9000000002, 'M2', 'BM2', 10 UNION ALL SELECT 9000000003, 'M3', 'BM3', 11 UNION ALL SELECT 9000000004, 'M4', 'BM4', 12;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'P' AND Op = 'I' AND Product_ID BETWEEN 9000000002 AND 9000000004) = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3 THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info multi-row INSERT logs 3 x (P,I)', @ok;

-- multi-row update
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Product_Info SET Pro_MRP = 77 WHERE Product_ID BETWEEN 9000000002 AND 9000000004;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'P' AND Op = 'U' AND Product_ID BETWEEN 9000000002 AND 9000000004) = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3 THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info multi-row UPDATE logs 3 x (P,U), one row per product', @ok;

-- multi-row update where only some rows really change
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Product_Info SET Pro_MRP = CASE WHEN Product_ID = 9000000003 THEN 78 ELSE 77 END WHERE Product_ID BETWEEN 9000000002 AND 9000000004;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000003 AND Source = 'P' AND Op = 'U') THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info multi-row UPDATE logs only the rows whose value changed', @ok;

-- NULL -> value and value -> NULL are changes (NULL-safe compare)
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Product_Info SET Product_Title = NULL WHERE Product_ID = 9000000002;
UPDATE dbo.Product_Info SET Product_Title = 'back' WHERE Product_ID = 9000000002;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000002 AND Source = 'P' AND Op = 'U') = 2 THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info value->NULL and NULL->value both log (P,U)', @ok;

-- changing the primary-ish id itself: old id is a delete, new id an insert
DELETE FROM dbo.VBH_Change_Log;
UPDATE dbo.Product_Info SET Product_ID = 9000000014 WHERE Product_ID = 9000000004;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000004 AND Source = 'P' AND Op = 'D')
               AND EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000014 AND Source = 'P' AND Op = 'I')
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 2 THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info UPDATE of Product_ID logs (P,D) for the old id and (P,I) for the new id', @ok;

-- multi-row delete
DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.Product_Info WHERE Product_ID IN (9000000002, 9000000003, 9000000014);
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'P' AND Op = 'D') = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3 THEN 1 ELSE 0 END;
EXEC #chk N'Product_Info multi-row DELETE logs 3 x (P,D)', @ok;

DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;
