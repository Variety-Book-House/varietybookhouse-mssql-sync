using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Core;

public enum CycleOutcome
{
    /// <summary>The log was empty.</summary>
    Empty,
    /// <summary>Every chunk got an answer and the database was updated.</summary>
    Ok,
    /// <summary>401/403/503 etc. Rows untouched; fix the config.</summary>
    ConfigError,
    /// <summary>5xx / timeout / network. Rows untouched; retry after backoff.</summary>
    TransientError,
}

public sealed class CycleResult
{
    public bool DryRun { get; set; }
    public CycleOutcome Outcome { get; set; }
    public string? Message { get; set; }
    /// <summary>True when the read hit the limit and the cycle succeeded, so another cycle should run now.</summary>
    public bool AnyMore { get; set; }

    public int LogRowsRead { get; set; }
    public int ItemsSent { get; set; }
    public int DeletedProducts { get; set; }
    public int NoBarcodeProducts { get; set; }
    public Dictionary<string, int> StatusCounts { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

    public int LogRowsDeleted { get; set; }
    public int LogRowsDeadLettered { get; set; }
    public int LogRowsRetried { get; set; }
    /// <summary>Log rows left in place because the request did not get a usable answer.</summary>
    public int LogRowsLeft { get; set; }

    public bool Succeeded => Outcome == CycleOutcome.Ok || Outcome == CycleOutcome.Empty;

    internal void Count(string status, int n = 1)
    {
        StatusCounts.TryGetValue(status, out var c);
        StatusCounts[status] = c + n;
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append(DryRun ? "[dry run] " : "").Append(Outcome)
          .Append(": read=").Append(LogRowsRead)
          .Append(" sent=").Append(ItemsSent)
          .Append(" deletedProducts=").Append(DeletedProducts)
          .Append(" noBarcode=").Append(NoBarcodeProducts);
        foreach (var kv in StatusCounts.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
        if (!DryRun)
        {
            sb.Append(" | log: deleted=").Append(LogRowsDeleted)
              .Append(" dead=").Append(LogRowsDeadLettered)
              .Append(" retry=").Append(LogRowsRetried)
              .Append(" left=").Append(LogRowsLeft);
        }
        if (!string.IsNullOrEmpty(Message)) sb.Append(" (").Append(Message).Append(')');
        return sb.ToString();
    }
}

public sealed class SyncEngineOptions
{
    public int BatchSize { get; set; } = 100;
    public int LogReadLimit { get; set; } = 1000;
    public int MaxAttempts { get; set; } = 3;
}

/// <summary>One drain cycle: read log -> current rows -> payload -> POST -> settle log rows.</summary>
public sealed class SyncEngine : ISyncEngine
{
    private readonly IChangeStore _store;
    private readonly ISyncApi _api;
    private readonly ISyncLog _log;
    private readonly SyncEngineOptions _options;
    private bool _markFailing;

    public SyncEngine(IChangeStore store, ISyncApi api, ISyncLog log, SyncEngineOptions options)
    {
        _store = store;
        _api = api;
        _log = log;
        _options = options;
        if (options.BatchSize < 1 || options.BatchSize > PayloadBuilder.MaxChunkSize) throw new ArgumentOutOfRangeException(nameof(options), "BatchSize must be 1..200");
        if (options.LogReadLimit < 1) throw new ArgumentOutOfRangeException(nameof(options), "LogReadLimit must be >= 1");
        if (options.MaxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxAttempts must be >= 1");
    }

    public async Task<CycleResult> RunCycleAsync(bool dryRun, CancellationToken ct)
    {
        var result = new CycleResult { DryRun = dryRun };
        var entries = await _store.ReadLogAsync(_options.LogReadLimit, ct).ConfigureAwait(false);
        result.LogRowsRead = entries.Count;
        if (entries.Count == 0)
        {
            result.Outcome = CycleOutcome.Empty;
            return result;
        }

        var productIds = entries.Select(e => e.ProductId).Distinct().ToList();
        var rows = await _store.LoadProductsAsync(productIds, ct).ConfigureAwait(false);
        var barcodes = rows.Select(r => PayloadBuilder.NormalizeBarcode(r.Barcode))
            .Where(b => b != null).Select(b => b!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var loaded = barcodes.Count == 0
            ? new Dictionary<string, long>()
            : await _store.LoadMaxProductIdByBarcodeAsync(barcodes, ct).ConfigureAwait(false);
        // SQL Server compares barcodes case-insensitively (default collation), so do the same here.
        var maxByBarcode = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in loaded)
        {
            if (!maxByBarcode.TryGetValue(kv.Key, out var cur) || kv.Value > cur) maxByBarcode[kv.Key] = kv.Value;
        }

        var plan = PayloadBuilder.Build(entries, rows, maxByBarcode);
        result.DeletedProducts = plan.DeletedProducts;
        result.NoBarcodeProducts = plan.NoBarcodeProducts;

        // Rows that will never be sent are settled straight away.
        var dropped = plan.DeletedProductLogIds.Concat(plan.NoBarcodeLogIds).ToList();
        if (!dryRun && dropped.Count > 0)
        {
            await _store.DeleteLogAsync(dropped, ct).ConfigureAwait(false);
            result.LogRowsDeleted += dropped.Count;
        }

        result.Outcome = CycleOutcome.Ok;
        var chunks = PayloadBuilder.Chunk(plan.Items, _options.BatchSize).ToList();
        for (var c = 0; c < chunks.Count; c++)
        {
            var chunk = chunks[c];
            var response = await _api.PostAsync(chunk.Select(p => p.Item).ToList(), dryRun, ct).ConfigureAwait(false);

            if (response.Outcome == ApiOutcome.ConfigError || response.Outcome == ApiOutcome.Transient)
            {
                var left = chunks.Skip(c).Sum(ch => ch.Sum(p => p.Entries.Count));
                result.LogRowsLeft += left;
                if (response.Outcome == ApiOutcome.ConfigError)
                {
                    result.Outcome = CycleOutcome.ConfigError;
                    result.Message = "website rejected the configuration (HTTP " + (response.HttpStatus?.ToString() ?? "?") + ": " + response.Error
                        + "). Check api.baseUrl / api.apiKey and MSSQL_SYNC_API_KEY on the website.";
                    _log.Error("Sync stopped: " + result.Message);
                }
                else
                {
                    result.Outcome = CycleOutcome.TransientError;
                    result.Message = "website unavailable (" + (response.HttpStatus.HasValue ? "HTTP " + response.HttpStatus : "no response") + ": " + response.Error + ")";
                    _log.Warn("Sync paused: " + result.Message + "; " + left + " log rows kept for retry.");
                }
                break;
            }

            result.ItemsSent += chunk.Count;

            if (response.Outcome == ApiOutcome.BadRequest)
            {
                var ids = chunk.SelectMany(p => p.Entries.Select(e => e.LogId)).ToList();
                result.Count("request_rejected", chunk.Count);
                _log.Error("Website rejected a batch of " + chunk.Count + " items (HTTP " + response.HttpStatus + ": " + response.Error + "). This is a bug in the sync service; the rows are dead-lettered.");
                if (!dryRun)
                {
                    await _store.MoveToDeadAsync(ids, Truncate("request rejected: " + response.Error), ct).ConfigureAwait(false);
                    result.LogRowsDeadLettered += ids.Count;
                }
                continue;
            }

            await SettleChunkAsync(chunk, response.Results, dryRun, result, ct).ConfigureAwait(false);
        }

        result.AnyMore = result.Outcome == CycleOutcome.Ok && entries.Count >= _options.LogReadLimit;
        return result;
    }

    private async Task SettleChunkAsync(List<PlannedItem> chunk, IReadOnlyList<SyncResultDto> results, bool dryRun, CycleResult result, CancellationToken ct)
    {
        var byId = new Dictionary<long, SyncResultDto>();
        foreach (var r in results)
        {
            if (r.MssqlProductId.HasValue && !byId.ContainsKey(r.MssqlProductId.Value)) byId[r.MssqlProductId.Value] = r;
        }

        var processed = new List<long>();
        var settledProducts = new List<long>();   // products whose state the website has settled: recorded for the reconcile
        var retry = new List<long>();
        var dead = new Dictionary<string, List<long>>(StringComparer.Ordinal);

        for (var i = 0; i < chunk.Count; i++)
        {
            var planned = chunk[i];
            var id = planned.Item.MssqlProductId;
            // Results come back in request order; an invalid item may carry a null id.
            SyncResultDto? r = null;
            if (i < results.Count && (results[i].MssqlProductId == null || results[i].MssqlProductId == id)) r = results[i];
            else if (byId.TryGetValue(id, out var found)) r = found;

            var status = r?.Status;
            var logIds = planned.Entries.Select(e => e.LogId).ToList();

            if (SyncStatuses.IsProcessed(status))
            {
                result.Count(status!);
                processed.AddRange(logIds);
                settledProducts.Add(id);
            }
            else if (status == SyncStatuses.Invalid)
            {
                result.Count(status);
                var reason = Truncate("invalid: " + (r!.Reason ?? "no reason given"));
                _log.Warn("Product " + id + " rejected as invalid (" + (r.Reason ?? "no reason") + "); dead-lettered.");
                AddTo(dead, reason, logIds);
                // Sending the same data again is rejected the same way, so the reconcile must not re-send it every night.
                // (An 'error' that ran out of attempts is NOT recorded: it may have been the website's fault, so the reconcile retries it.)
                settledProducts.Add(id);
            }
            else
            {
                // "error", an unknown status, or no result for this item: count an attempt.
                var label = status == SyncStatuses.Error ? SyncStatuses.Error : (status == null ? "missing_result" : "unknown_status");
                result.Count(label);
                var attempts = planned.Entries.Max(e => e.Attempts) + 1;
                var why = status == SyncStatuses.Error ? (r!.Reason ?? "error") : (status == null ? "no result returned for item" : "unknown status '" + status + "'");
                if (attempts >= _options.MaxAttempts)
                {
                    _log.Warn("Product " + id + " failed " + attempts + " times (" + why + "); dead-lettered.");
                    AddTo(dead, Truncate("error after " + attempts + " attempts: " + why), logIds);
                }
                else
                {
                    retry.AddRange(logIds);
                }
            }
        }

        if (dryRun) return;
        if (processed.Count > 0)
        {
            await _store.DeleteLogAsync(processed, ct).ConfigureAwait(false);
            result.LogRowsDeleted += processed.Count;
        }
        if (retry.Count > 0)
        {
            await _store.IncrementAttemptsAsync(retry, ct).ConfigureAwait(false);
            result.LogRowsRetried += retry.Count;
        }
        foreach (var kv in dead)
        {
            await _store.MoveToDeadAsync(kv.Value, kv.Key, ct).ConfigureAwait(false);
            result.LogRowsDeadLettered += kv.Value.Count;
        }
        await RecordSettledAsync(settledProducts, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores the hash of what the website has settled. It is a bookkeeping side effect of the sync and
    /// must never break it: on an install without the reconcile objects (or without the grants) the sync keeps
    /// working, and the problem is reported once until it goes away.
    /// </summary>
    private async Task RecordSettledAsync(List<long> productIds, CancellationToken ct)
    {
        if (productIds.Count == 0) return;
        try
        {
            await _store.MarkSyncedAsync(productIds, ct).ConfigureAwait(false);
            if (_markFailing)
            {
                _markFailing = false;
                _log.Info("Recording synced products for the reconcile works again.");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (_markFailing) return;
            _markFailing = true;
            _log.Warn("Could not record " + productIds.Count + " synced product(s) for the nightly reconcile; syncing continues. "
                + "Run the current sql/install.sql and create-sync-login.sql. This warning repeats only after a success.", ex);
        }
    }

    private static void AddTo(Dictionary<string, List<long>> map, string key, IEnumerable<long> ids)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<long>();
        list.AddRange(ids);
    }

    internal static string Truncate(string s) => s.Length <= 400 ? s : s.Substring(0, 400);
}
