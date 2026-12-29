-- Service Broker disabled on the whole database: billing UPDATE must still succeed and log.
DECLARE @ok bit, @before decimal(18,2), @after decimal(18,2), @err nvarchar(500), @sql nvarchar(400);
DECLARE @p bigint;
SET @p = 9000000071;
DELETE FROM dbo.Product_Info WHERE Product_ID = @p;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (@p, 'NOBROKER', 'BNB', 100);
EXEC #drain;
DELETE FROM dbo.VBH_Change_Log;

SET @sql = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE';
EXEC (@sql);
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 0) THEN 1 ELSE 0 END;
EXEC #chk N'isolation: test precondition, Broker is disabled', @ok;

SELECT @before = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = @p;
SET @ok = 0; SET @err = NULL;
BEGIN TRY
    BEGIN TRAN; UPDATE dbo.Product_Info SET Pro_MRP = Pro_MRP + 1 WHERE Product_ID = @p; COMMIT TRAN;
    SELECT @after = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = @p;
    SET @ok = CASE WHEN @after = @before + 1 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH
    SET @err = ERROR_MESSAGE(); IF @@TRANCOUNT > 0 ROLLBACK TRAN;
END CATCH
IF @err IS NOT NULL PRINT N'  error: ' + @err;
EXEC #chk N'isolation: billing UPDATE succeeds with Service Broker DISABLED', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'isolation: ...and the change is still logged (Broker disabled)', @ok;

SET @sql = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE';
EXEC (@sql);
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 1) THEN 1 ELSE 0 END;
EXEC #chk N'isolation: Broker re-enabled for the following tests', @ok;

DELETE FROM dbo.Product_Info WHERE Product_ID = @p;
DELETE FROM dbo.VBH_Change_Log;
-- messages sent while Broker was off may sit in sys.transmission_queue; they are cleaned by uninstall
EXEC #drain;
