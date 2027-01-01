using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;

namespace Vbh.Sync.Data;

/// <summary>
/// IChangeStore over System.Data.SqlClient.
/// All T-SQL here must stay SQL Server 2008 R2 compatible: no THROW, IIF, CONCAT, FORMAT,
/// TRY_CAST, STRING_AGG, OFFSET/FETCH, multi-row VALUES, CREATE OR ALTER, DROP IF EXISTS.
/// Product_Info / Admin_Stock / *_Master are heaps without indexes, so every read is one
/// set-based statement per cycle (no per-row subqueries).
/// </summary>
public sealed class SqlChangeStore : IChangeStore, IReconcileStore
{
    /// <summary>Ids per IN (...) list; well under the 2100-parameter limit.</summary>
    internal const int MaxParams = 1000;
    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;

    public SqlChangeStore(string connectionString, int commandTimeoutSeconds = 60)
    {
        _connectionString = connectionString;
        _commandTimeoutSeconds = commandTimeoutSeconds;
    }

    public async Task<IReadOnlyList<ChangeEntry>> ReadLogAsync(int limit, CancellationToken ct)
    {
        const string sql =
            "SELECT TOP (@n) LogId, Product_ID, Source, Op, ChangedAt, Attempts " +
            "FROM dbo.VBH_Change_Log ORDER BY LogId;";
        var list = new List<ChangeEntry>();
        using (var conn = await OpenAsync(ct).ConfigureAwait(false))
        using (var cmd = Command(conn, sql))
        {
            cmd.Parameters.Add("@n", SqlDbType.Int).Value = limit;
            using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    list.Add(new ChangeEntry
                    {
                        LogId = r.GetInt64(0),
                        ProductId = r.GetInt64(1),
                        Source = FirstChar(r.GetString(2)),
                        Op = FirstChar(r.GetString(3)),
                        ChangedAt = r.GetDateTime(4),
                        Attempts = r.IsDBNull(5) ? 0 : Convert.ToInt32(r.GetValue(5)),
                    });
                }
            }
        }
        return list;
    }

    public async Task<IReadOnlyList<ProductRow>> LoadProductsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct)
    {
        var rows = new List<ProductRow>();
        if (productIds.Count == 0) return rows;
        using (var conn = await OpenAsync(ct).ConfigureAwait(false))
        {
            foreach (var chunk in Chunks(productIds.Distinct().ToList()))
            {
                var sb = new StringBuilder();
                sb.Append("SELECT p.Product_ID, p.Product_Title, p.Pro_MRP, p.Product_Barcode, ")
                  .Append("pm.Publication, sm.Subjaect, am.Author, s.Qty ")
                  .Append("FROM dbo.Product_Info p ")
                  .Append("LEFT JOIN dbo.Publication_Master pm ON pm.Publication_Id = p.Publication_Id ")
                  .Append("LEFT JOIN dbo.Subjaect_Master sm ON sm.Subjaect_Id = p.Subjaect_Id ")
                  .Append("LEFT JOIN dbo.Author_Master am ON am.Author_Id = p.Author_Id ")
                  .Append("LEFT JOIN dbo.Admin_Stock s ON s.Product_ID = p.Product_ID ")
                  .Append("WHERE p.Product_ID IN (");
                using (var cmd = Command(conn, ""))
                {
                    AppendParams(sb, cmd, chunk, SqlDbType.BigInt);
                    sb.Append(");");
                    cmd.CommandText = sb.ToString();
                    using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    {
                        while (await r.ReadAsync(ct).ConfigureAwait(false))
                        {
                            rows.Add(new ProductRow
                            {
                                ProductId = r.GetInt64(0),
                                Title = StringOrNull(r, 1),
                                Mrp = r.IsDBNull(2) ? (decimal?)null : r.GetDecimal(2),
                                Barcode = StringOrNull(r, 3),
                                Publisher = StringOrNull(r, 4),
                                Subject = StringOrNull(r, 5),
                                Author = StringOrNull(r, 6),
                                Qty = StringOrNull(r, 7),
                            });
                        }
                    }
                }
            }
        }
        return rows;
    }

    public async Task<IReadOnlyDictionary<string, long>> LoadMaxProductIdByBarcodeAsync(IReadOnlyCollection<string> barcodes, CancellationToken ct)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (barcodes.Count == 0) return map;
        using (var conn = await OpenAsync(ct).ConfigureAwait(false))
        {
            foreach (var chunk in Chunks(barcodes.Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            {
                // One scan of the heap per chunk: GROUP BY over the trimmed barcode.
                var sb = new StringBuilder();
                sb.Append("SELECT x.b, MAX(x.Product_ID) FROM (")
                  .Append("SELECT LTRIM(RTRIM(Product_Barcode)) AS b, Product_ID FROM dbo.Product_Info ")
                  .Append("WHERE Product_ID IS NOT NULL AND Product_Barcode IS NOT NULL) x WHERE x.b IN (");
                using (var cmd = Command(conn, ""))
                {
                    AppendParams(sb, cmd, chunk, SqlDbType.VarChar);
                    sb.Append(") GROUP BY x.b;");
                    cmd.CommandText = sb.ToString();
                    using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    {
                        while (await r.ReadAsync(ct).ConfigureAwait(false))
                        {
                            var b = r.GetString(0);
                            var id = r.GetInt64(1);
                            if (!map.TryGetValue(b, out var cur) || id > cur) map[b] = id;
                        }
                    }
                }
            }
        }
        return map;
    }

    /// <summary>
    /// Upserts the current hash (dbo.VBH_Product_Hash, the single definition shared with the reconcile)
    /// of each settled product. UPDATE then INSERT instead of MERGE: plain and safe on 2008 R2.
    /// </summary>
    public Task MarkSyncedAsync(IReadOnlyCollection<long> productIds, CancellationToken ct)
    {
        const string sql =
            "SET XACT_ABORT ON; BEGIN TRAN; " +
            "UPDATE h SET Hash = v.Hash, SyncedAtUtc = GETUTCDATE() " +
            "FROM dbo.VBH_Sync_Hash h JOIN dbo.VBH_Product_Hash v ON v.Product_ID = h.Product_ID " +
            "WHERE v.Product_ID IN ({0}); " +
            "INSERT INTO dbo.VBH_Sync_Hash (Product_ID, Hash) " +
            "SELECT v.Product_ID, v.Hash FROM dbo.VBH_Product_Hash v " +
            "WHERE v.Product_ID IN ({0}) AND NOT EXISTS (SELECT 1 FROM dbo.VBH_Sync_Hash h WHERE h.Product_ID = v.Product_ID); " +
            "COMMIT TRAN;";
        return ExecuteForIdsAsync(sql, productIds, null, ct);
    }

    public async Task<ReconcileState> GetStateAsync(CancellationToken ct)
    {
        const string sql =
            "SELECT BaselineAtUtc, LastReconcileAtUtc, (SELECT COUNT_BIG(*) FROM dbo.VBH_Sync_Hash) " +
            "FROM dbo.VBH_Sync_State WHERE Id = 1;";
        using (var conn = await OpenAsync(ct).ConfigureAwait(false))
        using (var cmd = Command(conn, sql))
        using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("dbo.VBH_Sync_State has no row; run sql/install.sql.");
            return new ReconcileState
            {
                BaselineAtUtc = UtcOrNull(r, 0),
                LastRunAtUtc = UtcOrNull(r, 1),
                TrackedProducts = r.GetInt64(2),
            };
        }
    }

    public Task<ReconcileResult> ReconcileAsync(int maxEnqueue, bool dryRun, CancellationToken ct) =>
        ExecReconcileAsync("reconcile", maxEnqueue, dryRun, false, ct);

    public Task<ReconcileResult> BaselineAsync(bool dryRun, bool force, CancellationToken ct) =>
        ExecReconcileAsync("baseline", ReconcileOptions.DefaultMaxEnqueue, dryRun, force, ct);

    private async Task<ReconcileResult> ExecReconcileAsync(string mode, int maxEnqueue, bool dryRun, bool force, CancellationToken ct)
    {
        using (var conn = await OpenAsync(ct).ConfigureAwait(false))
        using (var cmd = new SqlCommand("dbo.VBH_Reconcile", conn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Math.Max(_commandTimeoutSeconds, 600) })
        {
            cmd.Parameters.Add("@Mode", SqlDbType.VarChar, 10).Value = mode;
            cmd.Parameters.Add("@MaxEnqueue", SqlDbType.Int).Value = maxEnqueue;
            cmd.Parameters.Add("@DryRun", SqlDbType.Bit).Value = dryRun;
            cmd.Parameters.Add("@Force", SqlDbType.Bit).Value = force;
            using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("dbo.VBH_Reconcile returned no result row.");
                return new ReconcileResult
                {
                    Mode = r.GetString(0),
                    DryRun = r.GetBoolean(1),
                    Tracked = r.GetInt32(2),
                    Missing = r.GetInt32(3),
                    Changed = r.GetInt32(4),
                    Removed = r.GetInt32(5),
                    SkippedPending = r.GetInt32(6),
                    Enqueued = r.GetInt32(7),
                    Remaining = r.GetInt32(8),
                };
            }
        }
    }

    private static DateTime? UtcOrNull(SqlDataReader r, int i) =>
        r.IsDBNull(i) ? (DateTime?)null : DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);

    public Task DeleteLogAsync(IReadOnlyCollection<long> logIds, CancellationToken ct) =>
        ExecuteForIdsAsync("DELETE FROM dbo.VBH_Change_Log WHERE LogId IN ({0});", logIds, null, ct);

    public Task IncrementAttemptsAsync(IReadOnlyCollection<long> logIds, CancellationToken ct) =>
        ExecuteForIdsAsync("UPDATE dbo.VBH_Change_Log SET Attempts = Attempts + 1 WHERE LogId IN ({0});", logIds, null, ct);

    public Task MoveToDeadAsync(IReadOnlyCollection<long> logIds, string reason, CancellationToken ct)
    {
        var r = reason.Length > 400 ? reason.Substring(0, 400) : reason;
        // One transaction per chunk: copy, then delete exactly the copied ids.
        const string sql =
            "SET XACT_ABORT ON; BEGIN TRAN; " +
            "INSERT INTO dbo.VBH_Change_Dead (LogId, Product_ID, Source, Op, ChangedAt, FailedAt, Attempts, LastError) " +
            "SELECT LogId, Product_ID, Source, Op, ChangedAt, GETDATE(), Attempts + 1, @reason " +
            "FROM dbo.VBH_Change_Log WHERE LogId IN ({0}); " +
            "DELETE FROM dbo.VBH_Change_Log WHERE LogId IN ({0}); " +
            "COMMIT TRAN;";
        return ExecuteForIdsAsync(sql, logIds, cmd => cmd.Parameters.Add("@reason", SqlDbType.NVarChar, 400).Value = r, ct);
    }

    private async Task ExecuteForIdsAsync(string template, IReadOnlyCollection<long> ids, Action<SqlCommand>? extra, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        using (var conn = await OpenAsync(ct).ConfigureAwait(false))
        {
            foreach (var chunk in Chunks(ids.Distinct().ToList()))
            {
                using (var cmd = Command(conn, ""))
                {
                    var sb = new StringBuilder();
                    AppendParams(sb, cmd, chunk, SqlDbType.BigInt);
                    cmd.CommandText = string.Format(template, sb);
                    extra?.Invoke(cmd);
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Opens a pooled connection. Used by `check` to verify connectivity.</summary>
    public async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqlConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private SqlCommand Command(SqlConnection conn, string sql) =>
        new SqlCommand(sql, conn) { CommandTimeout = _commandTimeoutSeconds };

    private static void AppendParams<T>(StringBuilder sb, SqlCommand cmd, IReadOnlyList<T> values, SqlDbType type)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var name = "@p" + i;
            sb.Append(name);
            var p = type == SqlDbType.VarChar ? cmd.Parameters.Add(name, type, 50) : cmd.Parameters.Add(name, type);
            p.Value = values[i]!;
        }
    }

    internal static IEnumerable<List<T>> Chunks<T>(List<T> items)
    {
        for (var i = 0; i < items.Count; i += MaxParams)
            yield return items.GetRange(i, Math.Min(MaxParams, items.Count - i));
    }

    private static string? StringOrNull(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i));

    private static char FirstChar(string s) => string.IsNullOrEmpty(s) ? ' ' : s[0];
}
