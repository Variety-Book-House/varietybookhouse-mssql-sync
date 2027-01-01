using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Data;

internal static class SqlHelpers
{
    /// <summary>Ids per IN (...) list; well under the 2100-parameter limit.</summary>
    internal const int MaxParams = 1000;

    public static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        var conn = new SqlConnection(connectionString);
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

    public static SqlCommand Command(SqlConnection conn, string sql, int timeoutSeconds) =>
        new SqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };

    public static void AppendParams<T>(StringBuilder sb, SqlCommand cmd, IReadOnlyList<T> values, SqlDbType type)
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

    public static IEnumerable<List<T>> Chunks<T>(List<T> items)
    {
        for (var i = 0; i < items.Count; i += MaxParams)
            yield return items.GetRange(i, Math.Min(MaxParams, items.Count - i));
    }

    public static string? StringOrNull(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i));
}
