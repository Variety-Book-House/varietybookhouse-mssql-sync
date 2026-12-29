-- Coalescing: 2,000 separate single-row updates ring the doorbell exactly once.
DECLARE @ok bit, @i int, @ep0 int, @logs int, @wakes int, @endpoints int, @pending bit, @msgs int;
DECLARE @t TABLE (h uniqueidentifier, mt sysname);
DECLARE @h uniqueidentifier, @t0 datetime, @ms int;

DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000051;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000051, 'BELL', 'BBELL', 111);
EXEC #drain;
DELETE FROM dbo.VBH_Change_Log;
SELECT @ep0 = COUNT(*) FROM sys.conversation_endpoints ce JOIN sys.services s ON s.service_id = ce.service_id WHERE s.name = N'//VBH/Sync/Service';

SET @i = 0;
WHILE @i < 2000
BEGIN
    UPDATE dbo.Product_Info SET Pro_MRP = CASE WHEN Pro_MRP = 111 THEN 112 ELSE 111 END WHERE Product_ID = 9000000051;
    SET @i = @i + 1;
END

SELECT @logs = COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID = 9000000051 AND Source = 'P' AND Op = 'U';
SELECT @wakes = COUNT(*) FROM dbo.VBH_Sync_Queue WHERE message_type_name = N'//VBH/Sync/Wake';
SELECT @endpoints = COUNT(*) FROM sys.conversation_endpoints ce JOIN sys.services s ON s.service_id = ce.service_id WHERE s.name = N'//VBH/Sync/Service';
SELECT @pending = Pending FROM dbo.VBH_Sync_State WHERE Id = 1;

SET @ok = CASE WHEN @logs = 2000 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: 2,000 updates wrote 2,000 log rows', @ok;
SET @ok = CASE WHEN @wakes = 1 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: 2,000 updates produced exactly ONE wake message in the queue', @ok;
SET @ok = CASE WHEN @endpoints - @ep0 BETWEEN 1 AND 2 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: 2,000 updates opened exactly one dialog (2 new conversation endpoints at most, not 4,000)', @ok;
SET @ok = CASE WHEN @pending = 1 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: flag stays Pending = 1 until the service re-arms it', @ok;

-- WAITFOR (RECEIVE) wakes immediately because a message is waiting
SET @t0 = GETDATE();
WAITFOR (RECEIVE TOP (100) conversation_handle, message_type_name FROM dbo.VBH_Sync_Queue INTO @t), TIMEOUT 10000;
SET @ms = DATEDIFF(MILLISECOND, @t0, GETDATE());
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM @t WHERE mt = N'//VBH/Sync/Wake') AND @ms < 3000 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: WAITFOR (RECEIVE ...) returns the wake message without waiting for the timeout', @ok;

DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT DISTINCT h FROM @t;
OPEN c; FETCH NEXT FROM c INTO @h;
WHILE @@FETCH_STATUS = 0 BEGIN END CONVERSATION @h; FETCH NEXT FROM c INTO @h; END
CLOSE c; DEALLOCATE c;
EXEC #drain;   -- picks up the EndDialog message(s) and re-arms the flag

SELECT @msgs = COUNT(*) FROM dbo.VBH_Sync_Queue;
SET @ok = CASE WHEN @msgs = 0 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: queue is empty after the receiver ended the conversation', @ok;

-- an empty queue: WAITFOR times out and returns nothing
DELETE FROM @t;
SET @t0 = GETDATE();
WAITFOR (RECEIVE TOP (100) conversation_handle, message_type_name FROM dbo.VBH_Sync_Queue INTO @t), TIMEOUT 2000;
SET @ms = DATEDIFF(MILLISECOND, @t0, GETDATE());
SET @ok = CASE WHEN NOT EXISTS (SELECT 1 FROM @t) AND @ms >= 1800 AND @ms < 6000 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: WAITFOR (RECEIVE ...) on an empty queue times out and returns no rows', @ok;

-- after the receiver re-armed the flag, the next change rings again
UPDATE dbo.Product_Info SET Pro_MRP = 200 WHERE Product_ID = 9000000051;
SELECT @wakes = COUNT(*) FROM dbo.VBH_Sync_Queue WHERE message_type_name = N'//VBH/Sync/Wake';
SET @ok = CASE WHEN @wakes = 1 THEN 1 ELSE 0 END;
EXEC #chk N'doorbell: after the flag is re-armed the next change rings once more', @ok;

DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000051;
DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;
