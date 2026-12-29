-- RUNS AS the low-privilege login (real connection). It behaves like the billing app.
DECLARE @ok bit, @before decimal(18,2), @after decimal(18,2), @err nvarchar(500), @n int;

SET @ok = CASE WHEN SUSER_SNAME() = N'vbh_test_billing' AND USER_NAME() <> N'dbo'
               AND IS_MEMBER(N'db_owner') = 0 AND IS_SRVROLEMEMBER(N'sysadmin') = 0 THEN 1 ELSE 0 END;
EXEC #chk N'lowpriv: connected as a non-dbo, non-db_owner, non-sysadmin login', @ok;

-- It cannot even read the sync objects directly ...
SET @ok = 0;
BEGIN TRY SELECT @n = COUNT(*) FROM dbo.VBH_Change_Log; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'lowpriv: the billing login has no SELECT on the log (only ownership chaining reaches it)', @ok;
SET @ok = 0;
BEGIN TRY EXEC dbo.VBH_Ring_Doorbell; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'lowpriv: the billing login cannot call the doorbell proc directly', @ok;

-- ... but its normal billing UPDATEs work
SELECT @before = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = 9000000501;
SET @ok = 0; SET @err = NULL;
BEGIN TRY
    BEGIN TRAN; UPDATE dbo.Product_Info SET Pro_MRP = Pro_MRP + 5 WHERE Product_ID = 9000000501; COMMIT TRAN;
    SELECT @after = Pro_MRP FROM dbo.Product_Info WHERE Product_ID = 9000000501;
    SET @ok = CASE WHEN @after = @before + 5 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH
    SET @err = ERROR_MESSAGE(); IF @@TRANCOUNT > 0 ROLLBACK TRAN;
END CATCH
IF @err IS NOT NULL PRINT N'  error: ' + @err;
EXEC #chk N'lowpriv: SELECT/UPDATE-only login can UPDATE Product_Info', @ok;

SET @ok = 0; SET @err = NULL;
BEGIN TRY
    BEGIN TRAN; UPDATE dbo.Admin_Stock SET Qty = '7' WHERE Admin_Stock_ID = 9000000501; COMMIT TRAN;
    SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000501 AND Qty = '7') THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH
    SET @err = ERROR_MESSAGE(); IF @@TRANCOUNT > 0 ROLLBACK TRAN;
END CATCH
IF @err IS NOT NULL PRINT N'  error: ' + @err;
EXEC #chk N'lowpriv: SELECT/UPDATE-only login can UPDATE Admin_Stock', @ok;
