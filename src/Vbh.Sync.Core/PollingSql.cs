namespace Vbh.Sync.Core;

/// <summary>
/// Every statement the polling mode sends to the billing database. They are plain SELECTs: the login
/// needs SELECT on five tables and nothing else, and nothing is ever created, changed or deleted.
/// This file holds ONLY SQL text, so tests/sql/lint-2008.sh can check it for syntax that SQL Server 2008 R2
/// does not have. The hash below is the one and only definition in C#; it is the body of the view
/// dbo.VBH_Product_Hash in sql/install.sql (a unit test compares the two texts, an integration test their rows).
/// </summary>
public static class PollingSql
{
    /// <summary>
    /// Session settings sent in front of each statement. They live in the connection and touch no data.
    /// LOW deadlock priority and a 20 second lock wait make this service the one that gives way
    /// when billing holds a lock; the next round simply tries again.
    /// </summary>
    public const string SessionPrefix = @"SET NOCOUNT ON; SET DEADLOCK_PRIORITY LOW; SET LOCK_TIMEOUT 20000; ";

    /// <summary>
    /// One number that changes when any synced column of any row changes. XOR style aggregate of 32 bit row
    /// checksums: cheap, but it can collide and ignores row order, so it is only ever used to skip work,
    /// never to decide that nothing changed for longer than polling.fullScanMinutes.
    /// It covers the same tables as the hash (Product_Info, Admin_Stock and the three masters) and never joins.
    /// </summary>
    public const string ProbeSelect = @"
SELECT CAST(ISNULL((SELECT CHECKSUM_AGG(BINARY_CHECKSUM(p.Product_ID, p.Product_Title, p.Product_Barcode, p.Pro_MRP, p.Publication_Id, p.Subjaect_Id, p.Author_Id)) FROM dbo.Product_Info p), 0) AS bigint)
     + 3  * CAST(ISNULL((SELECT CHECKSUM_AGG(BINARY_CHECKSUM(s.Product_ID, s.Qty)) FROM dbo.Admin_Stock s), 0) AS bigint)
     + 5  * CAST(ISNULL((SELECT CHECKSUM_AGG(BINARY_CHECKSUM(m.Publication_Id, m.Publication)) FROM dbo.Publication_Master m), 0) AS bigint)
     + 7  * CAST(ISNULL((SELECT CHECKSUM_AGG(BINARY_CHECKSUM(m.Subjaect_Id, m.Subjaect)) FROM dbo.Subjaect_Master m), 0) AS bigint)
     + 11 * CAST(ISNULL((SELECT CHECKSUM_AGG(BINARY_CHECKSUM(m.Author_Id, m.Author)) FROM dbo.Author_Master m), 0) AS bigint) AS Probe";

    /// <summary>
    /// One row per Product_ID the service can send (it exists and has a barcode that is not empty or "0"):
    /// SHA1 over title, barcode, MRP, publisher, subject and author NAME (through the masters) and the stock Qty,
    /// each trimmed and joined with CHAR(31). GROUP BY keeps one row per product when the heaps hold duplicates.
    /// IDENTICAL to the body of dbo.VBH_Product_Hash: change both together or every product looks changed.
    /// </summary>
    public const string FullHashSelect = @"
SELECT x.Product_ID, MAX(x.Hash) AS Hash
FROM (
    SELECT p.Product_ID,
           HASHBYTES('SHA1',
                 ISNULL(LTRIM(RTRIM(p.Product_Title)), '')   + CHAR(31)
               + ISNULL(LTRIM(RTRIM(p.Product_Barcode)), '') + CHAR(31)
               + ISNULL(CONVERT(varchar(30), p.Pro_MRP), '') + CHAR(31)
               + ISNULL(LTRIM(RTRIM(pm.Publication)), '')    + CHAR(31)
               + ISNULL(LTRIM(RTRIM(sm.Subjaect)), '')       + CHAR(31)
               + ISNULL(LTRIM(RTRIM(am.Author)), '')         + CHAR(31)
               + ISNULL(LTRIM(RTRIM(s.Qty)), '')) AS Hash
      FROM dbo.Product_Info p
      LEFT JOIN dbo.Publication_Master pm ON pm.Publication_Id = p.Publication_Id
      LEFT JOIN dbo.Subjaect_Master    sm ON sm.Subjaect_Id    = p.Subjaect_Id
      LEFT JOIN dbo.Author_Master      am ON am.Author_Id      = p.Author_Id
      LEFT JOIN dbo.Admin_Stock        s  ON s.Product_ID      = p.Product_ID
     WHERE p.Product_ID IS NOT NULL
       AND LTRIM(RTRIM(ISNULL(p.Product_Barcode, ''))) NOT IN ('', '0')
) x
GROUP BY x.Product_ID";

    /// <summary>One thread only: a background poller must not take CPU from the billing program.</summary>
    public const string Options = @" OPTION (MAXDOP 1);";

    /// <summary>The statement sent for the change probe.</summary>
    public const string ProbeSql = SessionPrefix + ProbeSelect + Options;

    /// <summary>The statement sent for the full pass.</summary>
    public const string FullHashSql = SessionPrefix + FullHashSelect + Options;

    /// <summary>
    /// For `check`: can this login write? 1 = yes. Uses HAS_PERMS_BY_NAME, which reads permissions and changes nothing.
    /// </summary>
    public const string WritePermissionSql = SessionPrefix + @"
SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.Product_Info', N'OBJECT', N'UPDATE'), 0)
     + ISNULL(HAS_PERMS_BY_NAME(N'dbo.Product_Info', N'OBJECT', N'INSERT'), 0)
     + ISNULL(HAS_PERMS_BY_NAME(N'dbo.Product_Info', N'OBJECT', N'DELETE'), 0)
     + ISNULL(HAS_PERMS_BY_NAME(N'dbo.Admin_Stock', N'OBJECT', N'UPDATE'), 0)
     + ISNULL(HAS_PERMS_BY_NAME(N'dbo.Admin_Stock', N'OBJECT', N'INSERT'), 0)
     + ISNULL(HAS_PERMS_BY_NAME(N'dbo.Admin_Stock', N'OBJECT', N'DELETE'), 0);";

    /// <summary>For `check`: server, database and the row counts of the five tables. Nothing is written.</summary>
    public const string InfoSql = SessionPrefix + @"
SELECT @@SERVERNAME, DB_NAME(),
       (SELECT COUNT_BIG(*) FROM dbo.Product_Info),
       (SELECT COUNT_BIG(*) FROM dbo.Admin_Stock),
       (SELECT COUNT_BIG(*) FROM dbo.Publication_Master),
       (SELECT COUNT_BIG(*) FROM dbo.Subjaect_Master),
       (SELECT COUNT_BIG(*) FROM dbo.Author_Master);";
}
