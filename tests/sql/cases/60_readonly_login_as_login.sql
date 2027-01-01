-- RUNS AS vbh_reader (real connection), the login polling mode uses. It can read the five tables and do nothing else.
DECLARE @ok bit, @n int, @sql nvarchar(400), @t sysname, @op varchar(20);

SET @ok = CASE WHEN SUSER_SNAME() = N'vbh_reader' AND IS_MEMBER(N'db_owner') = 0 AND IS_SRVROLEMEMBER(N'sysadmin') = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reader login: connected as vbh_reader (not db_owner, not sysadmin)', @ok;

-- ---- what it MUST be able to do: SELECT on the five tables -----------------------------------------
DECLARE tabs CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM (SELECT N'Product_Info' AS name UNION ALL SELECT N'Admin_Stock' UNION ALL SELECT N'Publication_Master' UNION ALL SELECT N'Subjaect_Master' UNION ALL SELECT N'Author_Master') v;
OPEN tabs; FETCH NEXT FROM tabs INTO @t;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @ok = 0;
    BEGIN TRY
        SET @sql = N'SELECT @n = COUNT(*) FROM dbo.' + @t;
        EXEC sp_executesql @sql, N'@n int OUTPUT', @n = @n OUTPUT;
        SET @ok = 1;
    END TRY
    BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
    DECLARE @label nvarchar(300) = N'reader login: can SELECT dbo.' + @t;
    EXEC #chk @label, @ok;
    FETCH NEXT FROM tabs INTO @t;
END
CLOSE tabs; DEALLOCATE tabs;

-- the same statements polling mode sends: aggregate checksum probe and SHA1 over joined rows
SET @ok = 0;
BEGIN TRY
    SELECT @n = CAST(CHECKSUM_AGG(BINARY_CHECKSUM(p.Product_ID, p.Product_Title, p.Product_Barcode, p.Pro_MRP, p.Publication_Id, p.Subjaect_Id, p.Author_Id)) AS int) FROM dbo.Product_Info p OPTION (MAXDOP 1);
    SELECT TOP 5 HASHBYTES('SHA1', ISNULL(LTRIM(RTRIM(p.Product_Title)), '') + CHAR(31) + ISNULL(LTRIM(RTRIM(s.Qty)), ''))
      FROM dbo.Product_Info p LEFT JOIN dbo.Admin_Stock s ON s.Product_ID = p.Product_ID;
    SET @ok = 1;
END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'reader login: the probe and hash queries run', @ok;

-- ---- what it must NOT be able to do ------------------------------------------------------------------
DECLARE writes CURSOR LOCAL FAST_FORWARD FOR
    SELECT t.name, o.op FROM (SELECT N'Product_Info' AS name UNION ALL SELECT N'Admin_Stock' UNION ALL SELECT N'Publication_Master' UNION ALL SELECT N'Subjaect_Master' UNION ALL SELECT N'Author_Master') t
    CROSS JOIN (SELECT 'INSERT' AS op UNION ALL SELECT 'UPDATE' UNION ALL SELECT 'DELETE' UNION ALL SELECT 'TRUNCATE') o;
OPEN writes; FETCH NEXT FROM writes INTO @t, @op;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @ok = 0;
    BEGIN TRY
        SET @sql = CASE @op
            WHEN 'INSERT' THEN N'INSERT INTO dbo.' + @t + N' DEFAULT VALUES'
            WHEN 'UPDATE' THEN N'UPDATE dbo.' + @t + N' SET ' + (CASE WHEN @t = N'Product_Info' THEN N'Product_ID = Product_ID' ELSE N'Center_ID = Center_ID' END) + N' WHERE 1 = 0'
            WHEN 'DELETE' THEN N'DELETE FROM dbo.' + @t + N' WHERE 1 = 0'
            ELSE N'TRUNCATE TABLE dbo.' + @t END;
        EXEC (@sql);
    END TRY
    BEGIN CATCH
        SET @ok = CASE WHEN ERROR_NUMBER() IN (229, 262, 1088) THEN 1 ELSE 0 END;   -- permission denied
        IF @ok = 0 PRINT ERROR_MESSAGE();
    END CATCH
    DECLARE @wlabel nvarchar(300) = N'reader login: ' + @op + N' on dbo.' + @t + N' is denied';
    EXEC #chk @wlabel, @ok;
    FETCH NEXT FROM writes INTO @t, @op;
END
CLOSE writes; DEALLOCATE writes;

SET @ok = 0;
BEGIN TRY CREATE TABLE dbo.VBH_Should_Not_Exist (a int); END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() IN (262, 2760) THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'reader login: CREATE TABLE is denied', @ok;

SET @ok = 0;
BEGIN TRY EXEC (N'CREATE TRIGGER dbo.trg_VBH_Should_Not_Exist ON dbo.Product_Info AFTER INSERT AS SELECT 1 WHERE 1 = 0'); END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() IN (262, 1088, 2104, 15151) THEN 1 ELSE 0 END; IF @ok = 0 PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'reader login: CREATE TRIGGER is denied', @ok;

SET @ok = 0;
BEGIN TRY EXEC (N'CREATE QUEUE dbo.VBH_Should_Not_Exist_Q'); END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_NUMBER() IN (262, 2760, 15151) THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'reader login: CREATE QUEUE is denied', @ok;

SET @ok = 0;
BEGIN TRY EXEC (N'ALTER DATABASE CURRENT SET ENABLE_BROKER'); END TRY
BEGIN CATCH SET @ok = 1; END CATCH
EXEC #chk N'reader login: ALTER DATABASE (Service Broker) is denied', @ok;
