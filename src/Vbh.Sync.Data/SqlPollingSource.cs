using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;

namespace Vbh.Sync.Data;

/// <summary>What `check` shows about the billing database (all read with SELECTs).</summary>
public sealed class PollingDbInfo
{
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public long ProductInfoRows { get; set; }
    public long AdminStockRows { get; set; }
    public long PublicationRows { get; set; }
    public long SubjectRows { get; set; }
    public long AuthorRows { get; set; }
    /// <summary>Number of INSERT/UPDATE/DELETE permissions the login holds on Product_Info and Admin_Stock (0 = read-only).</summary>
    public int WritePermissions { get; set; }
}

/// <summary>
/// The read-only side of polling mode. Every statement comes from <see cref="PollingSql"/> and is a SELECT, so the login
/// needs SELECT on Product_Info, Admin_Stock, Publication_Master, Subjaect_Master and Author_Master, and nothing else
/// (sql/create-readonly-login.sql). No temp tables, no transactions, no writes.
/// </summary>
public sealed class SqlPollingSource : IPollingSource
{
    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;

    public SqlPollingSource(string connectionString, int commandTimeoutSeconds = 300)
    {
        _connectionString = connectionString;
        _commandTimeoutSeconds = commandTimeoutSeconds;
    }

    public async Task<long> ReadProbeAsync(CancellationToken ct)
    {
        using (var conn = await SqlHelpers.OpenAsync(_connectionString, ct).ConfigureAwait(false))
        using (var cmd = SqlHelpers.Command(conn, PollingSql.ProbeSql, _commandTimeoutSeconds))
        {
            var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return v == null || v is DBNull ? 0L : Convert.ToInt64(v);
        }
    }

    public async Task<Dictionary<long, HashValue>> ReadHashesAsync(CancellationToken ct)
    {
        var map = new Dictionary<long, HashValue>(131072);
        var buf = new byte[HashValue.Size];
        using (var conn = await SqlHelpers.OpenAsync(_connectionString, ct).ConfigureAwait(false))
        using (var cmd = SqlHelpers.Command(conn, PollingSql.FullHashSql, _commandTimeoutSeconds))
        using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (r.IsDBNull(0) || r.IsDBNull(1)) continue;
                var n = r.GetBytes(1, 0, buf, 0, buf.Length);
                if (n != HashValue.Size) throw new InvalidOperationException("the hash column is not a 20 byte SHA1");
                map[r.GetInt64(0)] = HashValue.FromBytes(buf);
            }
        }
        return map;
    }

    /// <summary>For `check`: connection, row counts and whether the login can write (it should not).</summary>
    public async Task<PollingDbInfo> ReadInfoAsync(CancellationToken ct)
    {
        var info = new PollingDbInfo();
        using (var conn = await SqlHelpers.OpenAsync(_connectionString, ct).ConfigureAwait(false))
        {
            using (var cmd = SqlHelpers.Command(conn, PollingSql.InfoSql, 60))
            using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    info.Server = Convert.ToString(r.GetValue(0)) ?? "";
                    info.Database = Convert.ToString(r.GetValue(1)) ?? "";
                    info.ProductInfoRows = r.GetInt64(2);
                    info.AdminStockRows = r.GetInt64(3);
                    info.PublicationRows = r.GetInt64(4);
                    info.SubjectRows = r.GetInt64(5);
                    info.AuthorRows = r.GetInt64(6);
                }
            }
            using (var cmd = SqlHelpers.Command(conn, PollingSql.WritePermissionSql, 60))
            {
                var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                info.WritePermissions = v == null || v is DBNull ? 0 : Convert.ToInt32(v);
            }
        }
        return info;
    }
}
