-- Prepended by run.sh to every case file. Not a case itself.
SET NOCOUNT ON;
GO
IF OBJECT_ID(N'tempdb..#chk') IS NOT NULL DROP PROCEDURE #chk;
GO
-- #chk: print one PASS/FAIL line (a NULL @ok counts as FAIL)
CREATE PROCEDURE #chk @name nvarchar(300), @ok bit
AS
BEGIN
    IF @ok = 1 PRINT N'PASS: ' + @name;
    ELSE PRINT N'FAIL: ' + @name;
END
GO
IF OBJECT_ID(N'tempdb..#drain') IS NOT NULL DROP PROCEDURE #drain;
GO
-- #drain: receive and end every conversation currently in the queue, then re-arm the flag.
-- (Only meaningful for a login with RECEIVE and UPDATE on VBH_Sync_State, i.e. sa here.)
CREATE PROCEDURE #drain
AS
BEGIN
    DECLARE @t TABLE (h uniqueidentifier);
    DECLARE @h uniqueidentifier;
    WHILE 1 = 1
    BEGIN
        DELETE FROM @t;
        RECEIVE conversation_handle FROM dbo.VBH_Sync_Queue INTO @t;
        IF NOT EXISTS (SELECT 1 FROM @t) BREAK;
        DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT DISTINCT h FROM @t;
        OPEN c;
        FETCH NEXT FROM c INTO @h;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            END CONVERSATION @h;
            FETCH NEXT FROM c INTO @h;
        END
        CLOSE c;
        DEALLOCATE c;
    END
    UPDATE dbo.VBH_Sync_State SET Pending = 0 WHERE Id = 1;
END
GO
