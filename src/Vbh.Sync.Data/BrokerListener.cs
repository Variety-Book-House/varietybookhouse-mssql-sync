using System;
using System.Data;
using System.Data.SqlClient;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;

namespace Vbh.Sync.Data;

/// <summary>
/// Waits on the Service Broker doorbell queue (dbo.VBH_Sync_Queue). The change log is the
/// source of truth; a wake only says "drain now". Uses one dedicated connection (re-opened
/// after any failure) so the idle wait costs a single blocked session.
/// SQL Server 2008 R2 compatible T-SQL only.
/// </summary>
public sealed class BrokerListener : IWakeSource, IDisposable
{
    public const string QueueName = "dbo.VBH_Sync_Queue";
    public const string WakeMessageType = "//VBH/Sync/Wake";

    // One round trip: blocking RECEIVE, then non-blocking RECEIVEs until empty (one RECEIVE
    // returns only one conversation group), END CONVERSATION for every handle (Wake and
    // EndDialog/Error alike), then re-arm the doorbell flag. Pending is reset on timeouts too:
    // if a SEND failed after the flag was set, the doorbell would otherwise stay silent.
    private const string ReceiveSql = @"
SET NOCOUNT ON;
DECLARE @t TABLE (h uniqueidentifier NOT NULL, mt sysname NOT NULL);
DECLARE @n int, @total int, @h uniqueidentifier;
WAITFOR (
    RECEIVE TOP (100) conversation_handle, message_type_name FROM dbo.VBH_Sync_Queue INTO @t
), TIMEOUT @ms;
SET @n = @@ROWCOUNT;
SET @total = @n;
WHILE @n > 0
BEGIN
    RECEIVE TOP (100) conversation_handle, message_type_name FROM dbo.VBH_Sync_Queue INTO @t;
    SET @n = @@ROWCOUNT;
    SET @total = @total + @n;
END
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT DISTINCT h FROM @t;
OPEN c;
FETCH NEXT FROM c INTO @h;
WHILE @@FETCH_STATUS = 0
BEGIN
    BEGIN TRY
        END CONVERSATION @h;
    END TRY
    BEGIN CATCH
        -- already closed: nothing to do
    END CATCH
    FETCH NEXT FROM c INTO @h;
END
CLOSE c;
DEALLOCATE c;
UPDATE dbo.VBH_Sync_State SET Pending = 0 WHERE Id = 1 AND Pending <> 0;
SELECT @total AS received, (SELECT COUNT(*) FROM @t WHERE mt = N'//VBH/Sync/Wake') AS wakes;";

    private const string HealthSql = @"
SET NOCOUNT ON;
SELECT
    (SELECT is_broker_enabled FROM sys.databases WHERE database_id = DB_ID()) AS broker_enabled,
    (SELECT COUNT(*) FROM sys.service_queues WHERE object_id = OBJECT_ID(N'dbo.VBH_Sync_Queue')) AS queue_exists,
    (SELECT is_receive_enabled FROM sys.service_queues WHERE object_id = OBJECT_ID(N'dbo.VBH_Sync_Queue')) AS receive_enabled;";

    private readonly string _connectionString;
    private readonly string _dedicatedConnectionString;
    private readonly ISyncLog _log;
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    private SqlConnection? _conn;

    public BrokerListener(string connectionString, ISyncLog log)
    {
        _connectionString = connectionString;
        // The waiting connection is never pooled: after a cancelled WAITFOR it is simply closed.
        _dedicatedConnectionString = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        _log = log;
    }

    public async Task<WakeResult> WaitForWakeAsync(TimeSpan timeout, CancellationToken ct)
    {
        var ms = (int)Math.Max(0, Math.Min(int.MaxValue - 1, timeout.TotalMilliseconds));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await GetConnectionAsync(ct).ConfigureAwait(false);
            using (var cmd = new SqlCommand(ReceiveSql, conn))
            {
                // The command must outlive the WAITFOR, otherwise the client aborts a healthy wait.
                cmd.CommandTimeout = (int)Math.Min(int.MaxValue, ms / 1000L + 60);
                cmd.Parameters.Add("@ms", SqlDbType.Int).Value = ms;
                try
                {
                    using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    {
                        var received = 0;
                        if (await r.ReadAsync(ct).ConfigureAwait(false)) received = r.GetInt32(0);
                        return received > 0 ? WakeResult.Woke : WakeResult.TimedOut;
                    }
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    // SqlClient raises SqlException/InvalidOperationException on Cancel(); the
                    // connection state is unknown afterwards, so drop it.
                    DropConnection();
                    throw new OperationCanceledException(ct);
                }
                catch
                {
                    DropConnection();
                    throw;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResetPendingAsync(CancellationToken ct)
    {
        using (var conn = new SqlConnection(_connectionString))
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            using (var cmd = new SqlCommand("UPDATE dbo.VBH_Sync_State SET Pending = 0 WHERE Id = 1 AND Pending <> 0;", conn) { CommandTimeout = 30 })
            {
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<HealthReport> CheckHealthAsync(CancellationToken ct)
    {
        var report = new HealthReport();
        using (var conn = new SqlConnection(_connectionString))
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            using (var cmd = new SqlCommand(HealthSql, conn) { CommandTimeout = 30 })
            using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    report.BrokerEnabled = !r.IsDBNull(0) && r.GetBoolean(0);
                    report.QueueExists = !r.IsDBNull(1) && r.GetInt32(1) > 0;
                    report.QueueReceiveEnabled = !r.IsDBNull(2) && r.GetBoolean(2);
                }
            }

            if (!report.BrokerEnabled)
            {
                report.Warnings.Add("Service Broker is disabled in this database (is_broker_enabled = 0; a restore turns it off). " +
                    "Changes are still synced on the safety poll, but not instantly. Fix after hours: ALTER DATABASE <db> SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE (or NEW_BROKER after a restore).");
            }
            if (!report.QueueExists)
            {
                report.Warnings.Add("Queue dbo.VBH_Sync_Queue does not exist. Run sql/install.sql.");
            }
            else if (!report.QueueReceiveEnabled)
            {
                try
                {
                    using (var alter = new SqlCommand("ALTER QUEUE dbo.VBH_Sync_Queue WITH STATUS = ON;", conn) { CommandTimeout = 30 })
                    {
                        await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    report.QueueReEnabled = true;
                    report.QueueReceiveEnabled = true;
                    report.Warnings.Add("Queue dbo.VBH_Sync_Queue was disabled (is_receive_enabled = 0); it has been re-enabled.");
                }
                catch (SqlException ex)
                {
                    report.Warnings.Add("Queue dbo.VBH_Sync_Queue is disabled and could not be re-enabled (SQL error " + ex.Number + "). Run: ALTER QUEUE dbo.VBH_Sync_Queue WITH STATUS = ON;");
                }
            }
        }
        return report;
    }

    private async Task<SqlConnection> GetConnectionAsync(CancellationToken ct)
    {
        if (_conn != null && _conn.State == ConnectionState.Open) return _conn;
        DropConnection();
        var conn = new SqlConnection(_dedicatedConnectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
        _conn = conn;
        return conn;
    }

    private void DropConnection()
    {
        var c = _conn;
        _conn = null;
        if (c == null) return;
        try
        {
            c.Dispose();
        }
        catch (Exception ex)
        {
            _log.Warn("Could not close the broker connection cleanly.", ex);
        }
    }

    public void Dispose()
    {
        DropConnection();
        _gate.Dispose();
    }
}
