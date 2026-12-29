-- A rolled-back billing transaction must leave no log row, no flag change and no message.
DECLARE @ok bit, @inside int, @after int, @msgs int, @pending bit;
DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000041;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000041, 'RB', 'BRB', 60);
EXEC #drain;                       -- empty queue, Pending = 0
DELETE FROM dbo.VBH_Change_Log;

BEGIN TRAN;
    UPDATE dbo.Product_Info SET Pro_MRP = 61 WHERE Product_ID = 9000000041;
    SELECT @inside = COUNT(*) FROM dbo.VBH_Change_Log;
ROLLBACK TRAN;

SELECT @after = COUNT(*) FROM dbo.VBH_Change_Log;
SELECT @msgs = COUNT(*) FROM dbo.VBH_Sync_Queue WHERE message_type_name = N'//VBH/Sync/Wake';
SELECT @pending = Pending FROM dbo.VBH_Sync_State WHERE Id = 1;

SET @ok = CASE WHEN @inside = 1 THEN 1 ELSE 0 END;
EXEC #chk N'rollback: the log row exists inside the transaction', @ok;
SET @ok = CASE WHEN @after = 0 THEN 1 ELSE 0 END;
EXEC #chk N'rollback: no log row after ROLLBACK', @ok;
SET @ok = CASE WHEN @msgs = 0 THEN 1 ELSE 0 END;
EXEC #chk N'rollback: no doorbell message after ROLLBACK', @ok;
SET @ok = CASE WHEN @pending = 0 THEN 1 ELSE 0 END;
EXEC #chk N'rollback: doorbell flag is back to 0 after ROLLBACK', @ok;

-- and a committed transaction does log
BEGIN TRAN;
    UPDATE dbo.Product_Info SET Pro_MRP = 62 WHERE Product_ID = 9000000041;
COMMIT TRAN;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'rollback: a committed transaction logs normally', @ok;

DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000041;
DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;
