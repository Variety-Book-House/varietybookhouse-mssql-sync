-- Failure isolation: whatever is broken on the sync side, the billing UPDATE must succeed.
-- Every scenario runs the UPDATE inside an explicit transaction and COMMITs it, so a doomed
-- transaction (error inside the trigger) would also show up as a failure.
DECLARE @ok bit, @before decimal(18,2), @after decimal(18,2), @err nvarchar(500), @logs int;
DECLARE @p bigint;
SET @p = 9000000061;
DELETE FROM dbo.Product_Info WHERE Product_ID = @p;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (@p, 'ISO', 'BISO', 100);

----------------------------------------------------------------------------------------------
-- 0. baseline: with everything healthy the same statement works and logs
EXEC #drain; DELETE FROM dbo.VBH_Change_Log;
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
EXEC #chk N'isolation: healthy baseline UPDATE succeeds', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'isolation: healthy baseline UPDATE is logged', @ok;

----------------------------------------------------------------------------------------------
-- 1. queue OFF
EXEC #drain; DELETE FROM dbo.VBH_Change_Log;
ALTER QUEUE dbo.VBH_Sync_Queue WITH STATUS = OFF;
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
EXEC #chk N'isolation: billing UPDATE succeeds with the queue OFF', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'isolation: ...and the change is still logged (queue OFF)', @ok;
ALTER QUEUE dbo.VBH_Sync_Queue WITH STATUS = ON;
EXEC #drain;

----------------------------------------------------------------------------------------------
-- 2. service dropped
EXEC #drain; DELETE FROM dbo.VBH_Change_Log;
DROP SERVICE [//VBH/Sync/Service];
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
EXEC #chk N'isolation: billing UPDATE succeeds with the Broker service DROPPED', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'isolation: ...and the change is still logged (service dropped)', @ok;
-- same with XACT_ABORT ON in the caller
EXEC #drain;
SELECT @before = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = @p;
SET @ok = 0; SET @err = NULL;
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRAN; UPDATE dbo.Product_Info SET Pro_MRP = Pro_MRP + 1 WHERE Product_ID = @p; COMMIT TRAN;
    SELECT @after = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = @p;
    SET @ok = CASE WHEN @after = @before + 1 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH
    SET @err = ERROR_MESSAGE(); IF @@TRANCOUNT > 0 ROLLBACK TRAN;
END CATCH
SET XACT_ABORT OFF;
IF @err IS NOT NULL PRINT N'  error: ' + @err;
EXEC #chk N'isolation: billing UPDATE succeeds with the service dropped and XACT_ABORT ON in the caller', @ok;
-- same with a SERIALIZABLE caller
EXEC #drain;
SELECT @before = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = @p;
SET @ok = 0; SET @err = NULL;
SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
BEGIN TRY
    BEGIN TRAN; UPDATE dbo.Product_Info SET Pro_MRP = Pro_MRP + 1 WHERE Product_ID = @p; COMMIT TRAN;
    SELECT @after = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = @p;
    SET @ok = CASE WHEN @after = @before + 1 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH
    SET @err = ERROR_MESSAGE(); IF @@TRANCOUNT > 0 ROLLBACK TRAN;
END CATCH
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
IF @err IS NOT NULL PRINT N'  error: ' + @err;
EXEC #chk N'isolation: billing UPDATE succeeds with the service dropped and a SERIALIZABLE caller', @ok;
CREATE SERVICE [//VBH/Sync/Service] ON QUEUE dbo.VBH_Sync_Queue ([//VBH/Sync/Contract]);
EXEC #drain;

----------------------------------------------------------------------------------------------
-- 3. service AND queue dropped
EXEC #drain; DELETE FROM dbo.VBH_Change_Log;
DROP SERVICE [//VBH/Sync/Service];
DROP QUEUE dbo.VBH_Sync_Queue;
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
EXEC #chk N'isolation: billing UPDATE succeeds with the service AND queue dropped', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'isolation: ...and the change is still logged (queue dropped)', @ok;
CREATE QUEUE dbo.VBH_Sync_Queue WITH STATUS = ON, RETENTION = OFF, POISON_MESSAGE_HANDLING (STATUS = OFF);
CREATE SERVICE [//VBH/Sync/Service] ON QUEUE dbo.VBH_Sync_Queue ([//VBH/Sync/Contract]);
UPDATE dbo.VBH_Sync_State SET Pending = 0 WHERE Id = 1;

----------------------------------------------------------------------------------------------
-- 4. log table missing
DELETE FROM dbo.VBH_Change_Log;
EXEC sp_rename N'dbo.VBH_Change_Log', N'VBH_Change_Log_hidden';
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
EXEC #chk N'isolation: Product_Info UPDATE succeeds with the log table missing', @ok;
-- Admin_Stock trigger too
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000161;
SET @ok = 0; SET @err = NULL;
BEGIN TRY
    BEGIN TRAN;
    INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty) VALUES (9000000161, @p, '5');
    UPDATE dbo.Admin_Stock SET Qty = '6' WHERE Admin_Stock_ID = 9000000161;
    COMMIT TRAN;
    SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000161 AND Qty = '6') THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH
    SET @err = ERROR_MESSAGE(); IF @@TRANCOUNT > 0 ROLLBACK TRAN;
END CATCH
IF @err IS NOT NULL PRINT N'  error: ' + @err;
EXEC #chk N'isolation: Admin_Stock INSERT+UPDATE succeed with the log table missing', @ok;
EXEC sp_rename N'dbo.VBH_Change_Log_hidden', N'VBH_Change_Log';

----------------------------------------------------------------------------------------------
-- 5. log table rejects the insert (CHECK constraint that always fails)
EXEC #drain; DELETE FROM dbo.VBH_Change_Log;
ALTER TABLE dbo.VBH_Change_Log WITH NOCHECK ADD CONSTRAINT CK_vbh_test_fail CHECK (1 = 0);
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
EXEC #chk N'isolation: billing UPDATE succeeds when the log INSERT fails a CHECK constraint', @ok;
SELECT @logs = COUNT(*) FROM dbo.VBH_Change_Log;
SET @ok = CASE WHEN @logs = 0 THEN 1 ELSE 0 END;
EXEC #chk N'isolation: ...and nothing half-written is left in the log (CHECK failure)', @ok;
ALTER TABLE dbo.VBH_Change_Log DROP CONSTRAINT CK_vbh_test_fail;

----------------------------------------------------------------------------------------------
-- 6. flag table missing
EXEC #drain; DELETE FROM dbo.VBH_Change_Log;
EXEC sp_rename N'dbo.VBH_Sync_State', N'VBH_Sync_State_hidden';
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
EXEC #chk N'isolation: billing UPDATE succeeds with the doorbell flag table missing', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'isolation: ...and the change is still logged (flag table missing)', @ok;
EXEC sp_rename N'dbo.VBH_Sync_State_hidden', N'VBH_Sync_State';

----------------------------------------------------------------------------------------------
-- 7. doorbell procedure missing
EXEC #drain; DELETE FROM dbo.VBH_Change_Log;
EXEC sp_rename N'dbo.VBH_Ring_Doorbell', N'VBH_Ring_Doorbell_hidden';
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
EXEC #chk N'isolation: billing UPDATE succeeds with the doorbell procedure missing', @ok;
EXEC sp_rename N'dbo.VBH_Ring_Doorbell_hidden', N'VBH_Ring_Doorbell';

----------------------------------------------------------------------------------------------
-- cleanup (Service Broker disabled is covered by 31_broker_disabled.sql)
DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000061;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000161;
DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;
