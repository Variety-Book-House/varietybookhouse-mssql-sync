using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Core;

/// <summary>Read-only access to the current product rows (plain SELECTs; no writes of any kind).</summary>
public interface IProductReader
{
    /// <summary>Current rows for the given Product_IDs. Missing ids are simply absent (deleted products).</summary>
    Task<IReadOnlyList<ProductRow>> LoadProductsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct);

    /// <summary>For each (trimmed) barcode, the highest Product_ID in Product_Info that holds it.</summary>
    Task<IReadOnlyDictionary<string, long>> LoadMaxProductIdByBarcodeAsync(IReadOnlyCollection<string> barcodes, CancellationToken ct);
}

/// <summary>
/// What <see cref="SyncEngine"/> needs: a queue of changed products with log-row semantics
/// (read, delete = settled, increment attempts, move to dead) plus the product reads.
/// "triggers" mode implements it over dbo.VBH_Change_Log; "polling" mode over a local state file
/// (<see cref="PollingChangeStore"/>).
/// </summary>
public interface IChangeStore : IProductReader
{
    /// <summary>Oldest log rows first (ORDER BY LogId), at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<ChangeEntry>> ReadLogAsync(int limit, CancellationToken ct);

    Task DeleteLogAsync(IReadOnlyCollection<long> logIds, CancellationToken ct);

    Task IncrementAttemptsAsync(IReadOnlyCollection<long> logIds, CancellationToken ct);

    /// <summary>
    /// Records, in dbo.VBH_Sync_Hash, the state of these products as the website has now settled it
    /// (the current hash from dbo.VBH_Product_Hash; products that cannot be synced are ignored).
    /// The nightly reconcile compares against these rows.
    /// </summary>
    Task MarkSyncedAsync(IReadOnlyCollection<long> productIds, CancellationToken ct);

    /// <summary>Moves log rows to dbo.VBH_Change_Dead (Attempts + 1, reason truncated to 400 chars) and deletes them from the log.</summary>
    Task MoveToDeadAsync(IReadOnlyCollection<long> logIds, string reason, CancellationToken ct);
}

public enum ApiOutcome
{
    /// <summary>HTTP 200 with a parsed per-item result list.</summary>
    Ok,
    /// <summary>401/403/404/405/503: wrong key, route missing or sync not configured. Retrying will not help until config changes.</summary>
    ConfigError,
    /// <summary>400/413/422: the body was rejected. Treated as a bug in this service.</summary>
    BadRequest,
    /// <summary>5xx, 408, 429, timeout, network error, unreadable 200 body.</summary>
    Transient,
}

public sealed class SyncResultDto
{
    public long? MssqlProductId { get; set; }
    public string Status { get; set; } = "";
    public string? ProductId { get; set; }
    public string? Reason { get; set; }
}

public sealed class SyncApiResponse
{
    public ApiOutcome Outcome { get; set; }
    public int? HttpStatus { get; set; }
    /// <summary>Short, secret-free description for the log.</summary>
    public string? Error { get; set; }
    public IReadOnlyList<SyncResultDto> Results { get; set; } = Array.Empty<SyncResultDto>();
}

public interface ISyncApi
{
    Task<SyncApiResponse> PostAsync(IReadOnlyList<SyncItem> items, bool dryRun, CancellationToken ct);
}

public interface IClock
{
    DateTime UtcNow { get; }
    Task Delay(TimeSpan delay, CancellationToken ct);
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new SystemClock();
    public DateTime UtcNow => DateTime.UtcNow;
    public Task Delay(TimeSpan delay, CancellationToken ct) => delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, ct);
}

/// <summary>Never pass API keys, passwords or request bodies to a log.</summary>
public interface ISyncLog
{
    void Info(string message);
    void Warn(string message, Exception? ex = null);
    void Error(string message, Exception? ex = null);
}

public enum WakeResult
{
    Woke,
    TimedOut,
}

public sealed class HealthReport
{
    public bool BrokerEnabled { get; set; }
    public bool QueueExists { get; set; }
    public bool QueueReceiveEnabled { get; set; }
    public bool QueueReEnabled { get; set; }
    public List<string> Warnings { get; } = new List<string>();
    public bool Healthy => BrokerEnabled && QueueExists && QueueReceiveEnabled;
}

/// <summary>The Service Broker doorbell (implemented by Vbh.Sync.Data.BrokerListener).</summary>
public interface IWakeSource
{
    Task<WakeResult> WaitForWakeAsync(TimeSpan timeout, CancellationToken ct);
    Task ResetPendingAsync(CancellationToken ct);
    Task<HealthReport> CheckHealthAsync(CancellationToken ct);
}

public interface ISyncEngine
{
    Task<CycleResult> RunCycleAsync(bool dryRun, CancellationToken ct);
}

/// <summary>Encrypts/decrypts secrets (DPAPI on Windows). Values are base64 without the "dpapi:" prefix.</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string protectedBase64);
}
