-- RUNS AS vbh_sync (real connection). Everything the service does must work; everything else must not.
DECLARE @ok bit, @n int, @err nvarchar(500), @h uniqueidentifier, @a int;
DECLARE @t TABLE (h uniqueidentifier, mt sysname);

SET @ok = CASE WHEN SUSER_SNAME() = N'vbh_sync' AND IS_MEMBER(N'db_owner') = 0 AND IS_SRVROLEMEMBER(N'sysadmin') = 0 THEN 1 ELSE 0 END;
EXEC #chk N'sync login: connected as vbh_sync (not db_owner, not sysadmin)', @ok;

-- ---- what it MUST be able to do -------------------------------------------------------------
SET @ok = 0;
BEGIN TRY SELECT @n = COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID BETWEEN 9000000601 AND 9000000603; SET @ok = CASE WHEN @n = 3 THEN 1 ELSE 0 END; END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can read the change log', @ok;

SET @ok = 0;
BEGIN TRY
    UPDATE dbo.VBH_Change_Log SET Attempts = Attempts + 1 WHERE Product_ID = 9000000602;
    SELECT @a = Attempts FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000602;
    SET @ok = CASE WHEN @a = 1 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can UPDATE Attempts on log rows', @ok;

SET @ok = 0;
BEGIN TRY
    INSERT dbo.VBH_Change_Dead (LogId, Product_ID, Source, Op, ChangedAt, Attempts, LastError)
    SELECT LogId, Product_ID, Source, Op, ChangedAt, Attempts, N'HTTP 400 test' FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000602;
    SET @ok = 1;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can INSERT into the dead-letter table', @ok;

SET @ok = 0;
BEGIN TRY
    DELETE FROM dbo.VBH_Change_Log WHERE Product_ID IN (9000000601, 9000000602);
    SELECT @n = COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID BETWEEN 9000000601 AND 9000000603;
    SET @ok = CASE WHEN @n = 1 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can DELETE log rows', @ok;

SET @ok = 0;
BEGIN TRY
    SELECT @n = CAST(Pending AS int) FROM dbo.VBH_Sync_State WHERE Id = 1;
    UPDATE dbo.VBH_Sync_State SET Pending = 0 WHERE Id = 1;
    SET @ok = CASE WHEN @n = 1 AND (SELECT Pending FROM dbo.VBH_Sync_State WHERE Id = 1) = 0 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can read and reset the doorbell flag', @ok;

SET @ok = 0;
BEGIN TRY
    WAITFOR (RECEIVE TOP (100) conversation_handle, message_type_name FROM dbo.VBH_Sync_Queue INTO @t), TIMEOUT 5000;
    SET @ok = CASE WHEN EXISTS (SELECT 1 FROM @t WHERE mt = N'//VBH/Sync/Wake') THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can WAITFOR (RECEIVE ...) the wake message', @ok;

SET @ok = 0;
BEGIN TRY
    DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT DISTINCT h FROM @t;
    OPEN c; FETCH NEXT FROM c INTO @h;
    WHILE @@FETCH_STATUS = 0 BEGIN END CONVERSATION @h; FETCH NEXT FROM c INTO @h; END
    CLOSE c; DEALLOCATE c;
    SET @ok = 1;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can END CONVERSATION on the received handles', @ok;

SET @ok = 0;
BEGIN TRY
    -- drain the rest (EndDialog messages), like the service loop does
    WHILE 1 = 1
    BEGIN
        DELETE FROM @t;
        RECEIVE conversation_handle, message_type_name FROM dbo.VBH_Sync_Queue INTO @t;
        IF NOT EXISTS (SELECT 1 FROM @t) BREAK;
        DECLARE c2 CURSOR LOCAL FAST_FORWARD FOR SELECT DISTINCT h FROM @t;
        OPEN c2; FETCH NEXT FROM c2 INTO @h;
        WHILE @@FETCH_STATUS = 0 BEGIN END CONVERSATION @h; FETCH NEXT FROM c2 INTO @h; END
        CLOSE c2; DEALLOCATE c2;
    END
    SET @ok = 1;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can drain the queue and end the EndDialog conversations', @ok;

SET @ok = 0;
BEGIN TRY
    SELECT @n = COUNT(*)
      FROM dbo.Product_Info p
      LEFT JOIN dbo.Publication_Master pu ON pu.Publication_Id = p.Publication_Id
      LEFT JOIN dbo.Subjaect_Master    su ON su.Subjaect_Id    = p.Subjaect_Id
      LEFT JOIN dbo.Author_Master      au ON au.Author_Id      = p.Author_Id
      LEFT JOIN dbo.Admin_Stock        st ON st.Product_ID     = p.Product_ID
     WHERE p.Product_ID IN (9000000601, 9000000603, 36836);
    SET @ok = CASE WHEN @n >= 2 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can read Product_Info joined to Publication/Subject/Author masters and Admin_Stock', @ok;

SET @ok = 0;
BEGIN TRY
    SELECT @n = COUNT(*) FROM dbo.Publication_Master;
    SELECT @n = COUNT(*) FROM dbo.Subjaect_Master;
    SELECT @n = COUNT(*) FROM dbo.Author_Master;
    SET @ok = 1;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can read each master table', @ok;

SET @ok = 0;
BEGIN TRY
    SELECT @n = is_receive_enabled FROM sys.service_queues WHERE name = N'VBH_Sync_Queue';
    SET @ok = CASE WHEN @n = 1 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can see sys.service_queues.is_receive_enabled for its queue', @ok;

SET @ok = 0;
BEGIN TRY
    SELECT @n = is_broker_enabled FROM sys.databases WHERE database_id = DB_ID();
    SET @ok = CASE WHEN @n = 1 THEN 1 ELSE 0 END;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can see sys.databases.is_broker_enabled', @ok;

SET @ok = 0;
BEGIN TRY
    ALTER QUEUE dbo.VBH_Sync_Queue WITH STATUS = ON;
    SET @ok = 1;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'sync login: can ALTER QUEUE ... WITH STATUS = ON (re-enable)', @ok;

-- ---- what it must NOT be able to do ---------------------------------------------------------
SET @ok = 0;
BEGIN TRY UPDATE dbo.Product_Info SET Pro_MRP = 1 WHERE Product_ID = 9000000601; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT UPDATE Product_Info', @ok;

SET @ok = 0;
BEGIN TRY INSERT dbo.Product_Info (Product_ID, Product_Title) VALUES (9000000699, 'x'); END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT INSERT into Product_Info', @ok;

SET @ok = 0;
BEGIN TRY DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000601; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT DELETE from Product_Info', @ok;

SET @ok = 0;
BEGIN TRY UPDATE dbo.Admin_Stock SET Qty = '1' WHERE Admin_Stock_ID = 36825; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT UPDATE Admin_Stock', @ok;

SET @ok = 0;
BEGIN TRY UPDATE dbo.Author_Master SET Author = N'x' WHERE Author_Id = -1; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT UPDATE a master table', @ok;

SET @ok = 0;
BEGIN TRY INSERT dbo.VBH_Change_Log (Product_ID, Source, Op) SELECT 1, 'P', 'U'; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT INSERT into the change log', @ok;

SET @ok = 0;
BEGIN TRY SELECT @n = COUNT(*) FROM dbo.VBH_Change_Dead; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT read the dead-letter table (insert-only)', @ok;

SET @ok = 0;
BEGIN TRY ALTER TABLE dbo.Product_Info ADD vbh_x int NULL; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() IN (229, 1088) THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT alter schema', @ok;

SET @ok = 0;
BEGIN TRY EXEC dbo.VBH_Ring_Doorbell; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() = 229 THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'sync login: CANNOT execute the doorbell proc', @ok;
