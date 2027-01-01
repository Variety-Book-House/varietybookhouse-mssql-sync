-- Nightly reconcile: dbo.VBH_Product_Hash, dbo.VBH_Sync_Hash and dbo.VBH_Reconcile (as sa).
-- The blind spots of the triggers are simulated with DISABLE TRIGGER (same effect as TRUNCATE,
-- BULK INSERT without FIRE_TRIGGERS, or a service that was down while objects were altered).
DECLARE @ok bit, @n int, @n2 int, @err nvarchar(500), @t1 datetime, @t2 datetime, @pid bigint, @exp int;
CREATE TABLE #r (Mode varchar(10), DryRun bit, Tracked int, Missing int, Changed int, Removed int,
                 SkippedPending int, Enqueued int, Remaining int);

-- ---- clean slate ----------------------------------------------------------------------------
DELETE FROM dbo.Admin_Stock  WHERE Product_ID BETWEEN 9000000701 AND 9000000730;
DELETE FROM dbo.Product_Info WHERE Product_ID BETWEEN 9000000701 AND 9000000730;
EXEC #drain;
DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.VBH_Sync_Hash;
UPDATE dbo.VBH_Sync_State SET BaselineAtUtc = NULL, LastReconcileAtUtc = NULL;

-- products that exist BEFORE the baseline (triggers on, so they are logged; the log is cleared again)
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000704, 'R4', 'BR704', 10);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000705, 'R5', 'BR705', 10);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000706, 'R6', 'BR706', 10);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000707, 'R7', 'BR707', 10);
INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty) VALUES (9000000704, 9000000704, '5');
INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty) VALUES (9000000705, 9000000705, '5');
DELETE FROM dbo.VBH_Change_Log;
EXEC #drain;

-- ---- the view: what is syncable -------------------------------------------------------------
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000708, 'R8 no barcode', '', 10);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000709, 'R9 zero barcode', ' 0 ', 10);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000710, 'R10 null barcode', NULL, 10);
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000704)
               AND NOT EXISTS (SELECT 1 FROM dbo.VBH_Product_Hash WHERE Product_ID IN (9000000708, 9000000709, 9000000710)) THEN 1 ELSE 0 END;
EXEC #chk N'hash view: products with an empty, NULL or "0" barcode are not tracked', @ok;

DELETE FROM dbo.VBH_Change_Log;   -- the inserts above were logged by the (enabled) triggers
SELECT @n = COUNT(*) FROM dbo.VBH_Product_Hash;
SELECT @n2 = COUNT(DISTINCT Product_ID) FROM dbo.Product_Info
 WHERE Product_ID IS NOT NULL AND LTRIM(RTRIM(ISNULL(Product_Barcode, ''))) NOT IN ('', '0');
SET @ok = CASE WHEN @n = @n2 AND @n > 100000 THEN 1 ELSE 0 END;
EXEC #chk N'hash view: one row per syncable product (matches a direct count of the real data)', @ok;

SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000704) = 1
               AND (SELECT DATALENGTH(Hash) FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000704) = 20 THEN 1 ELSE 0 END;
EXEC #chk N'hash view: a SHA1 (20 bytes) per product', @ok;

-- stability: the same row hashes the same; trailing blanks do not matter; a change of each synced field does
SELECT @n = COUNT(*) FROM dbo.VBH_Product_Hash v JOIN dbo.VBH_Product_Hash w ON w.Product_ID = v.Product_ID AND w.Hash = v.Hash;
SET @ok = CASE WHEN @n = (SELECT COUNT(*) FROM dbo.VBH_Product_Hash) THEN 1 ELSE 0 END;
EXEC #chk N'hash view: deterministic (two reads give identical hashes)', @ok;

-- ---- no baseline: the reconcile refuses ----------------------------------------------------
SET @ok = 0; SET @err = NULL;
BEGIN TRY EXEC dbo.VBH_Reconcile; END TRY
BEGIN CATCH SET @err = ERROR_MESSAGE(); SET @ok = CASE WHEN @err LIKE N'%no baseline%' THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'reconcile without a baseline refuses with a clear message', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reconcile without a baseline enqueues nothing', @ok;

-- ---- baseline --------------------------------------------------------------------------------
SET @ok = 0; SET @err = NULL;
BEGIN TRY EXEC dbo.VBH_Reconcile @Mode = 'nonsense'; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_MESSAGE() LIKE N'%@Mode must be%' THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'an unknown @Mode is rejected', @ok;
SET @ok = 0;
BEGIN TRY EXEC dbo.VBH_Reconcile @MaxEnqueue = 0; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_MESSAGE() LIKE N'%@MaxEnqueue%' THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'@MaxEnqueue < 1 is rejected', @ok;

INSERT #r EXEC dbo.VBH_Reconcile @Mode = 'baseline', @DryRun = 1;
SET @ok = CASE WHEN (SELECT Tracked FROM #r) = (SELECT COUNT(*) FROM dbo.VBH_Product_Hash)
               AND (SELECT Enqueued FROM #r) = 0 AND (SELECT DryRun FROM #r) = 1
               AND (SELECT COUNT(*) FROM dbo.VBH_Sync_Hash) = 0
               AND EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1 AND BaselineAtUtc IS NULL AND LastReconcileAtUtc IS NULL) THEN 1 ELSE 0 END;
EXEC #chk N'baseline --dry-run reports the count and writes nothing', @ok;
DELETE FROM #r;

INSERT dbo.VBH_Sync_Hash (Product_ID, Hash) SELECT -5, 0x01;   -- junk that a baseline must replace
INSERT #r EXEC dbo.VBH_Reconcile @Mode = 'baseline';
SET @ok = CASE WHEN (SELECT Mode FROM #r) = 'baseline' AND (SELECT Enqueued FROM #r) = 0
               AND (SELECT COUNT(*) FROM dbo.VBH_Sync_Hash) = (SELECT COUNT(*) FROM dbo.VBH_Product_Hash)
               AND NOT EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash WHERE Product_ID = -5)
               AND NOT EXISTS (SELECT 1 FROM dbo.VBH_Product_Hash v LEFT JOIN dbo.VBH_Sync_Hash h ON h.Product_ID = v.Product_ID AND h.Hash = v.Hash WHERE h.Product_ID IS NULL) THEN 1 ELSE 0 END;
EXEC #chk N'baseline records the current hash of every product and replaces old content', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'baseline enqueues NOTHING (no flood of the whole catalogue)', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1 AND BaselineAtUtc IS NOT NULL AND LastReconcileAtUtc IS NOT NULL) THEN 1 ELSE 0 END;
EXEC #chk N'baseline sets BaselineAtUtc and LastReconcileAtUtc', @ok;
DELETE FROM #r;

SET @ok = 0;
BEGIN TRY EXEC dbo.VBH_Reconcile @Mode = 'baseline'; END TRY
BEGIN CATCH SET @ok = CASE WHEN ERROR_MESSAGE() LIKE N'%baseline already exists%--force%' THEN 1 ELSE 0 END; END CATCH
EXEC #chk N'a second baseline is refused without @Force', @ok;
INSERT #r EXEC dbo.VBH_Reconcile @Mode = 'baseline', @DryRun = 1;
SET @ok = CASE WHEN (SELECT Tracked FROM #r) > 0 THEN 1 ELSE 0 END;
EXEC #chk N'a baseline --dry-run is allowed when a baseline exists', @ok;
DELETE FROM #r;
INSERT #r EXEC dbo.VBH_Reconcile @Mode = 'baseline', @Force = 1;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM #r) = 1 AND (SELECT Enqueued FROM #r) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'a second baseline works with @Force = 1', @ok;
DELETE FROM #r;

-- ---- reconcile right after the baseline: nothing to do ----------------------------------------
INSERT #r EXEC dbo.VBH_Reconcile;
SET @ok = CASE WHEN (SELECT Missing + Changed + Removed + SkippedPending + Enqueued + Remaining FROM #r) = 0
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reconcile right after the baseline finds no difference and enqueues nothing', @ok;
DELETE FROM #r;

-- ---- the triggers' blind spots ---------------------------------------------------------------
DISABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info;
DISABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000701, 'R1', 'BR701', 10);  -- new
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000702, 'R2', 'BR702', 10);  -- new
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000703, 'R3', 'BR703', 10);  -- new
UPDATE dbo.Product_Info SET Product_Title = 'R4 renamed' WHERE Product_ID = 9000000704;                              -- changed (title)
UPDATE dbo.Admin_Stock SET Qty = '4' WHERE Product_ID = 9000000705;                                                  -- changed (stock)
DELETE FROM dbo.Product_Info WHERE Product_ID = 9000000706;                                                          -- gone
UPDATE dbo.Product_Info SET Product_Barcode = '0' WHERE Product_ID = 9000000707;                                     -- no longer syncable
ENABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info;
ENABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'blind spot: the changes made with the triggers disabled were NOT logged (premise of the test)', @ok;

SELECT @t1 = LastReconcileAtUtc FROM dbo.VBH_Sync_State WHERE Id = 1;
INSERT #r EXEC dbo.VBH_Reconcile @DryRun = 1;
SET @ok = CASE WHEN (SELECT Missing FROM #r) = 3 AND (SELECT Changed FROM #r) = 2 AND (SELECT Removed FROM #r) = 2
               AND (SELECT Enqueued FROM #r) = 5 AND (SELECT Remaining FROM #r) = 0 AND (SELECT SkippedPending FROM #r) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'dry run counts 3 new, 2 changed, 2 removed and would enqueue 5', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 0
               AND EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash WHERE Product_ID IN (9000000706, 9000000707))
               AND EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1 AND LastReconcileAtUtc = @t1) THEN 1 ELSE 0 END;
EXEC #chk N'dry run writes nothing (log, hashes and LastReconcileAtUtc are untouched)', @ok;
DELETE FROM #r;

EXEC #drain;   -- flag to 0 so the doorbell of the real run can be observed
WAITFOR DELAY '00:00:00.100';
INSERT #r EXEC dbo.VBH_Reconcile;
SET @ok = CASE WHEN (SELECT Missing FROM #r) = 3 AND (SELECT Changed FROM #r) = 2 AND (SELECT Removed FROM #r) = 2
               AND (SELECT Enqueued FROM #r) = 5 AND (SELECT Remaining FROM #r) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'reconcile reports 3 new, 2 changed, 2 removed and enqueues 5', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 5
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'P' AND Op = 'I' AND Product_ID IN (9000000701, 9000000702, 9000000703)) = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Source = 'P' AND Op = 'U' AND Product_ID IN (9000000704, 9000000705)) = 2 THEN 1 ELSE 0 END;
EXEC #chk N'new products are enqueued as (P,I) = "created", changed ones as (P,U)', @ok;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Op = 'D') = 0
               AND NOT EXISTS (SELECT 1 FROM dbo.VBH_Change_Log WHERE Product_ID IN (9000000706, 9000000707, 9000000708, 9000000709, 9000000710)) THEN 1 ELSE 0 END;
EXEC #chk N'deleted, unsyncable and barcode-less products are never enqueued (deletes are not sent)', @ok;
SET @ok = CASE WHEN NOT EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash WHERE Product_ID IN (9000000706, 9000000707))
               AND EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash WHERE Product_ID IN (9000000704, 9000000705)) THEN 1 ELSE 0 END;
EXEC #chk N'stored hashes of vanished products are removed, those of changed products are kept until settled', @ok;
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM dbo.VBH_Sync_State WHERE Id = 1 AND LastReconcileAtUtc > @t1) THEN 1 ELSE 0 END;
EXEC #chk N'reconcile records LastReconcileAtUtc', @ok;
SET @ok = CASE WHEN (SELECT Pending FROM dbo.VBH_Sync_State WHERE Id = 1) = 1
               AND EXISTS (SELECT 1 FROM dbo.VBH_Sync_Queue WHERE message_type_name = N'//VBH/Sync/Wake') THEN 1 ELSE 0 END;
EXEC #chk N'reconcile rings the doorbell when it enqueued something', @ok;
DELETE FROM #r;

-- a second run while those rows still wait: skipped as pending, nothing doubled
INSERT #r EXEC dbo.VBH_Reconcile;
SET @ok = CASE WHEN (SELECT SkippedPending FROM #r) = 5 AND (SELECT Enqueued FROM #r) = 0
               AND (SELECT Missing + Changed FROM #r) = 0 AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 5 THEN 1 ELSE 0 END;
EXEC #chk N'products already waiting in the log are skipped (no duplicates)', @ok;
DELETE FROM #r;

-- the service settles them: it records the hash with the SAME statements SqlChangeStore.MarkSyncedAsync runs
UPDATE h SET Hash = v.Hash, SyncedAtUtc = GETUTCDATE()
  FROM dbo.VBH_Sync_Hash h JOIN dbo.VBH_Product_Hash v ON v.Product_ID = h.Product_ID
 WHERE v.Product_ID IN (9000000701, 9000000702, 9000000703, 9000000704, 9000000705);
INSERT dbo.VBH_Sync_Hash (Product_ID, Hash)
SELECT v.Product_ID, v.Hash FROM dbo.VBH_Product_Hash v
 WHERE v.Product_ID IN (9000000701, 9000000702, 9000000703, 9000000704, 9000000705)
   AND NOT EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash h WHERE h.Product_ID = v.Product_ID);
DELETE FROM dbo.VBH_Change_Log;
INSERT #r EXEC dbo.VBH_Reconcile;
SET @ok = CASE WHEN (SELECT Missing + Changed + Removed + SkippedPending + Enqueued FROM #r) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'after the service recorded the hashes a reconcile finds nothing (converges, no loop)', @ok;
DELETE FROM #r;

-- ---- batch cap ---------------------------------------------------------------------------------
DISABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info;
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000711, 'C1', 'BC711', 1);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000712, 'C2', 'BC712', 1);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000713, 'C3', 'BC713', 1);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000714, 'C4', 'BC714', 1);
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000715, 'C5', 'BC715', 1);
ENABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info;
INSERT #r EXEC dbo.VBH_Reconcile @MaxEnqueue = 3;
SET @ok = CASE WHEN (SELECT Missing FROM #r) = 5 AND (SELECT Enqueued FROM #r) = 3 AND (SELECT Remaining FROM #r) = 2
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 3
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID IN (9000000711, 9000000712, 9000000713)) = 3 THEN 1 ELSE 0 END;
EXEC #chk N'the batch cap limits one run to @MaxEnqueue (lowest Product_IDs first) and reports what remains', @ok;
DELETE FROM #r;
INSERT #r EXEC dbo.VBH_Reconcile @MaxEnqueue = 3;
SET @ok = CASE WHEN (SELECT SkippedPending FROM #r) = 3 AND (SELECT Enqueued FROM #r) = 2 AND (SELECT Remaining FROM #r) = 0
               AND (SELECT COUNT(*) FROM dbo.VBH_Change_Log) = 5 THEN 1 ELSE 0 END;
EXEC #chk N'the next run continues with the rest', @ok;
DELETE FROM #r;
INSERT #r EXEC dbo.VBH_Reconcile @MaxEnqueue = 1, @DryRun = 1;
SET @ok = CASE WHEN (SELECT Enqueued FROM #r) = 0 AND (SELECT Remaining FROM #r) = 0 THEN 1 ELSE 0 END;   -- all 5 are pending: nothing to report
EXEC #chk N'a dry run honours the pending skip too', @ok;
DELETE FROM #r;
DELETE FROM dbo.Product_Info WHERE Product_ID BETWEEN 9000000711 AND 9000000715;   -- (trigger logs these deletes)
DELETE FROM dbo.VBH_Change_Log;

-- ---- duplicate rows in the heaps must not break the hash ---------------------------------------
DISABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;
INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty) VALUES (9000000799, 9000000704, '9');   -- a second stock row
ENABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000704) = 1 THEN 1 ELSE 0 END;
EXEC #chk N'hash view: duplicate stock rows still give one row per product', @ok;
SET @ok = 0;
BEGIN TRY INSERT #r EXEC dbo.VBH_Reconcile @DryRun = 1; SET @ok = 1; END TRY
BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH
EXEC #chk N'reconcile copes with duplicate stock rows', @ok;
DELETE FROM #r;
DELETE FROM dbo.Admin_Stock WHERE Admin_Stock_ID = 9000000799;
DELETE FROM dbo.VBH_Change_Log;

-- ---- a renamed master changes every product that uses it (a trigger blind spot) ----------------
SELECT TOP 1 @pid = p.Publication_Id, @exp = COUNT(*)
  FROM dbo.Product_Info p JOIN dbo.VBH_Product_Hash v ON v.Product_ID = p.Product_ID
 WHERE p.Publication_Id IS NOT NULL
 GROUP BY p.Publication_Id HAVING COUNT(*) BETWEEN 2 AND 200 ORDER BY COUNT(*) DESC;
UPDATE dbo.Publication_Master SET Publication = RTRIM(Publication) + ' RENAMED' WHERE Publication_Id = @pid;
INSERT #r EXEC dbo.VBH_Reconcile @DryRun = 1;
SET @ok = CASE WHEN @exp >= 2 AND (SELECT Changed FROM #r) = @exp AND (SELECT Missing FROM #r) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'renaming a publisher is detected for exactly the products that use it', @ok;
DELETE FROM #r;
UPDATE dbo.Publication_Master SET Publication = REPLACE(Publication, ' RENAMED', '') WHERE Publication_Id = @pid;
INSERT #r EXEC dbo.VBH_Reconcile @DryRun = 1;
SET @ok = CASE WHEN (SELECT Changed + Missing FROM #r) = 0 THEN 1 ELSE 0 END;
EXEC #chk N'...and the difference is gone once the name is restored', @ok;
DELETE FROM #r;

-- ---- each synced field changes the hash ------------------------------------------------------------
INSERT dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES (9000000720, 'F', 'BF720', 10);
INSERT dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty) VALUES (9000000720, 9000000720, '1');
DELETE FROM dbo.VBH_Change_Log;
DECLARE @h0 varbinary(20), @h1 varbinary(20);
DISABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info;
DISABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;
SELECT @h0 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
UPDATE dbo.Product_Info SET Product_Title = 'F ' WHERE Product_ID = 9000000720;               -- trailing blank only
SELECT @h1 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
SET @ok = CASE WHEN @h0 = @h1 THEN 1 ELSE 0 END;
EXEC #chk N'hash ignores leading / trailing blanks', @ok;
UPDATE dbo.Product_Info SET Product_Title = 'G' WHERE Product_ID = 9000000720;
SELECT @h1 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
SET @ok = CASE WHEN @h0 <> @h1 THEN 1 ELSE 0 END;  EXEC #chk N'hash changes with the title', @ok;
UPDATE dbo.Product_Info SET Product_Title = 'F' WHERE Product_ID = 9000000720;
UPDATE dbo.Product_Info SET Product_Barcode = 'BF720x' WHERE Product_ID = 9000000720;
SELECT @h1 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
SET @ok = CASE WHEN @h0 <> @h1 THEN 1 ELSE 0 END;  EXEC #chk N'hash changes with the barcode', @ok;
UPDATE dbo.Product_Info SET Product_Barcode = 'BF720', Pro_MRP = 10.01 WHERE Product_ID = 9000000720;
SELECT @h1 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
SET @ok = CASE WHEN @h0 <> @h1 THEN 1 ELSE 0 END;  EXEC #chk N'hash changes with the MRP (even by one paisa)', @ok;
UPDATE dbo.Product_Info SET Pro_MRP = 10 WHERE Product_ID = 9000000720;
UPDATE dbo.Admin_Stock SET Qty = '2' WHERE Product_ID = 9000000720;
SELECT @h1 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
SET @ok = CASE WHEN @h0 <> @h1 THEN 1 ELSE 0 END;  EXEC #chk N'hash changes with the stock Qty', @ok;
UPDATE dbo.Admin_Stock SET Qty = '1' WHERE Product_ID = 9000000720;
UPDATE dbo.Product_Info SET Subjaect_Id = (SELECT TOP 1 Subjaect_Id FROM dbo.Subjaect_Master ORDER BY Subjaect_Id) WHERE Product_ID = 9000000720;
SELECT @h1 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
SET @ok = CASE WHEN @h0 <> @h1 THEN 1 ELSE 0 END;  EXEC #chk N'hash changes with the subject (via the master name)', @ok;
UPDATE dbo.Product_Info SET Subjaect_Id = NULL, Author_Id = (SELECT TOP 1 Author_Id FROM dbo.Author_Master WHERE LTRIM(RTRIM(Author)) <> '' ORDER BY Author_Id) WHERE Product_ID = 9000000720;
SELECT @h1 = Hash FROM dbo.VBH_Product_Hash WHERE Product_ID = 9000000720;
SET @ok = CASE WHEN @h0 <> @h1 THEN 1 ELSE 0 END;  EXEC #chk N'hash changes with the author (via the master name)', @ok;
ENABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info;
ENABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;

-- ---- the reconcile can not start twice at the same moment (application lock) -------------------------
-- (a second session is needed to prove the refusal; here: the lock is released after a run)
SET @ok = CASE WHEN NOT EXISTS (SELECT 1 FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND request_session_id = @@SPID) THEN 1 ELSE 0 END;
EXEC #chk N'the application lock is released after a run', @ok;

-- ---- cleanup --------------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.triggers WHERE name = N'trg_VBH_Product_Info_Sync' AND is_disabled = 1) ENABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info;
IF EXISTS (SELECT 1 FROM sys.triggers WHERE name = N'trg_VBH_Admin_Stock_Sync' AND is_disabled = 1) ENABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;
DELETE FROM dbo.Admin_Stock  WHERE Product_ID BETWEEN 9000000701 AND 9000000730;
DELETE FROM dbo.Product_Info WHERE Product_ID BETWEEN 9000000701 AND 9000000730;
DELETE FROM dbo.VBH_Change_Log;
DELETE FROM dbo.VBH_Sync_Hash;
UPDATE dbo.VBH_Sync_State SET BaselineAtUtc = NULL, LastReconcileAtUtc = NULL;
SET @ok = CASE WHEN (SELECT COUNT(*) FROM sys.triggers WHERE name LIKE N'trg[_]VBH%' AND is_disabled = 0) = 2 THEN 1 ELSE 0 END;
EXEC #chk N'cleanup: both triggers are enabled again', @ok;
EXEC #drain;
DROP TABLE #r;
