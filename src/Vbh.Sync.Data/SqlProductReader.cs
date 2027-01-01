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
/// The two reads of the current product rows, shared by both modes. Plain SELECTs on Product_Info, the three masters and
/// Admin_Stock: the login needs SELECT on those five tables and nothing else. SQL Server 2008 R2 compatible.
/// </summary>
public sealed class SqlProductReader : IProductReader
{
    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;

    public SqlProductReader(string connectionString, int commandTimeoutSeconds = 60)
    {
        _connectionString = connectionString;
        _commandTimeoutSeconds = commandTimeoutSeconds;
    }

    private Task<SqlConnection> OpenAsync(CancellationToken ct) => SqlHelpers.OpenAsync(_connectionString, ct);

    private SqlCommand Command(SqlConnection conn, string sql) => SqlHelpers.Command(conn, sql, _commandTimeoutSeconds);

    public async Task<IReadOnlyList<ProductRow>> LoadProductsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct)
    {
        var rows = new List<ProductRow>();
        if (productIds.Count == 0) return rows;
        using (var conn = await OpenAsync(ct).ConfigureAwait(false))
        {
            foreach (var chunk in SqlHelpers.Chunks(productIds.Distinct().ToList()))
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
                    SqlHelpers.AppendParams(sb, cmd, chunk, SqlDbType.BigInt);
                    sb.Append(");");
                    cmd.CommandText = sb.ToString();
                    using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    {
                        while (await r.ReadAsync(ct).ConfigureAwait(false))
                        {
                            rows.Add(new ProductRow
                            {
                                ProductId = r.GetInt64(0),
                                Title = SqlHelpers.StringOrNull(r, 1),
                                Mrp = r.IsDBNull(2) ? (decimal?)null : r.GetDecimal(2),
                                Barcode = SqlHelpers.StringOrNull(r, 3),
                                Publisher = SqlHelpers.StringOrNull(r, 4),
                                Subject = SqlHelpers.StringOrNull(r, 5),
                                Author = SqlHelpers.StringOrNull(r, 6),
                                Qty = SqlHelpers.StringOrNull(r, 7),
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
            foreach (var chunk in SqlHelpers.Chunks(barcodes.Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            {
                // One scan of the heap per chunk: GROUP BY over the trimmed barcode.
                var sb = new StringBuilder();
                sb.Append("SELECT x.b, MAX(x.Product_ID) FROM (")
                  .Append("SELECT LTRIM(RTRIM(Product_Barcode)) AS b, Product_ID FROM dbo.Product_Info ")
                  .Append("WHERE Product_ID IS NOT NULL AND Product_Barcode IS NOT NULL) x WHERE x.b IN (");
                using (var cmd = Command(conn, ""))
                {
                    SqlHelpers.AppendParams(sb, cmd, chunk, SqlDbType.VarChar);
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
}
