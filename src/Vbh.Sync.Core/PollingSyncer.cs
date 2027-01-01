using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Core;

public static class SyncModes
{
    /// <summary>Reads the billing database with plain SELECTs; keeps its state in a local file. Changes nothing in billing. The default.</summary>
    public const string Polling = "polling";
    /// <summary>Triggers, a change log and Service Broker installed inside the billing database by sql/install.sql.</summary>
    public const string Triggers = "triggers";
}

public sealed class PollingOptions
{
    public const int DefaultIntervalSeconds = 60;
    public const int DefaultFullScanMinutes = 60;
    public const int DefaultMaxPerCycle = 5000;

    /// <summary>How often the change probe runs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(DefaultIntervalSeconds);
    /// <summary>The full pass runs at least this often, whatever the probe says (the probe can collide).</summary>
    public TimeSpan FullScanInterval { get; set; } = TimeSpan.FromMinutes(DefaultFullScanMinutes);
    /// <summary>Most products one round may send; the rest waits for the next round.</summary>
    public int MaxPerCycle { get; set; } = DefaultMaxPerCycle;
    /// <summary>A dead-lettered product is tried again after this long even if it did not change (like the nightly reconcile of triggers mode).</summary>
    public TimeSpan DeadRetryAfter { get; set; } = TimeSpan.FromHours(24);
}

/// <summary>The read-only side of the billing database (implemented by Vbh.Sync.Data.SqlPollingSource).</summary>
public interface IPollingSource
{
    /// <summary>The one-number change probe (<see cref="PollingSql.ProbeSql"/>).</summary>
    Task<long> ReadProbeAsync(CancellationToken ct);

    /// <summary>Product_ID -> hash for every product the service can send (<see cref="PollingSql.FullHashSql"/>).</summary>
    Task<Dictionary<long, HashValue>> ReadHashesAsync(CancellationToken ct);
}

public enum PollOutcome
{
    /// <summary>No baseline or catchup was recorded: nothing is read or sent.</summary>
    NoBaseline,
    /// <summary>The probe matched the last one and the full pass is not due: nothing was done.</summary>
    Unchanged,
    /// <summary>The full pass ran and every pending product was answered (possibly none were pending).</summary>
    Synced,
    /// <summary>401/403/404/503 and the like. Nothing changed; back off.</summary>
    ConfigError,
    /// <summary>5xx, timeout, network. Nothing changed for the unanswered products; back off.</summary>
    TransientError,
    /// <summary>A dry run: counts only.</summary>
    DryRun,
    /// <summary>baseline or catchup declined (already exists, or the database returned no products).</summary>
    Refused,
    /// <summary>baseline or catchup finished and the baseline is recorded.</summary>
    Done,
    /// <summary>catchup sent some products but is not complete (limit reached, or products still retrying).</summary>
    Partial,
    /// <summary>The database returned no products while the state tracks some: nothing is changed or sent.</summary>
    Anomaly,
}

public sealed class PollResult
{
    public PollOutcome Outcome { get; set; }
    public string? Message { get; set; }
    public bool DryRun { get; set; }
    public long? Probe { get; set; }
    public bool FullScanRan { get; set; }

    /// <summary>Products the full pass found (with a usable barcode).</summary>
    public int Tracked { get; set; }
    /// <summary>Pending: not in the state yet (sent as "created").</summary>
    public int Created { get; set; }
    /// <summary>Pending: hash differs from the settled one (sent as "updated").</summary>
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    /// <summary>Dead-lettered and unchanged since: waiting for a change or the retry time.</summary>
    public int Parked { get; set; }
    /// <summary>In the state but gone from the database (dropped from the state, never sent).</summary>
    public int Removed { get; set; }
    /// <summary>Pending products left for the next round because of polling.maxPerCycle.</summary>
    public int Deferred { get; set; }

    public int ItemsSent { get; set; }
    public int Settled { get; set; }
    public int DeadLettered { get; set; }
    public int Retried { get; set; }
    public int Left { get; set; }
    public int Unresolved { get; set; }
    public Dictionary<string, int> StatusCounts { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

    public bool NeedsBackoff => Outcome == PollOutcome.ConfigError || Outcome == PollOutcome.TransientError;

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append(DryRun ? "[dry run] " : "").Append(Outcome);
        if (Outcome == PollOutcome.Unchanged) return sb.Append(": probe unchanged, nothing to do").ToString();
        sb.Append(": tracked=").Append(Tracked)
          .Append(" new=").Append(Created)
          .Append(" changed=").Append(Updated)
          .Append(" unchanged=").Append(Unchanged)
          .Append(" removed=").Append(Removed);
        if (Parked > 0) sb.Append(" parkedDead=").Append(Parked);
        if (Deferred > 0) sb.Append(" deferred=").Append(Deferred);
        if (!DryRun && (ItemsSent > 0 || Settled > 0 || DeadLettered > 0 || Retried > 0 || Left > 0))
        {
            sb.Append(" | sent=").Append(ItemsSent);
            foreach (var kv in StatusCounts.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
            sb.Append(" settled=").Append(Settled).Append(" dead=").Append(DeadLettered).Append(" retry=").Append(Retried).Append(" left=").Append(Left);
        }
        if (!string.IsNullOrEmpty(Message)) sb.Append(" (").Append(Message).Append(')');
        return sb.ToString();
    }
}

/// <summary>
/// Polling mode, one round at a time. Everything read from the billing database is a SELECT; everything remembered is in
/// <see cref="PollingState"/> (saved atomically to a local file). Sending, retrying and dead-lettering are the unchanged
/// <see cref="SyncEngine"/> over a <see cref="PollingChangeStore"/>.
///
///   probe -> (changed, or full pass due) -> full pass -> diff against the state -> pending (capped) -> engine -> state
///
/// Guarantees:
/// - nothing is sent until a baseline or a complete catchup exists (refuses, and says so);
/// - a hash is recorded only for a product the website answered, and it is the hash read BEFORE the payload was loaded,
///   so the state is never newer than what was sent (a change made in between is simply sent again next round);
/// - HTTP level failures leave everything untouched and the caller backs off;
/// - the probe is only an optimisation: a full pass runs at least every <see cref="PollingOptions.FullScanInterval"/>,
///   and after any round that left something unfinished the probe is forgotten so the next round does a full pass.
/// </summary>
public sealed class PollingSyncer
{
    private readonly IPollingSource _source;
    private readonly IProductReader _reader;
    private readonly IPollingStateStore _stateStore;
    private readonly ISyncApi _api;
    private readonly ISyncLog _log;
    private readonly IClock _clock;
    private readonly SyncEngineOptions _engineOptions;
    private readonly PollingOptions _options;
    private PollingState? _state;

    public PollingSyncer(IPollingSource source, IProductReader reader, IPollingStateStore stateStore, ISyncApi api, ISyncLog log,
        IClock clock, SyncEngineOptions engineOptions, PollingOptions options)
    {
        _source = source;
        _reader = reader;
        _stateStore = stateStore;
        _api = api;
        _log = log;
        _clock = clock;
        _engineOptions = engineOptions;
        _options = options;
        if (options.MaxPerCycle < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxPerCycle must be >= 1");
    }

    public StateLoadStatus? LoadStatus { get; private set; }
    public PollingOptions Options => _options;

    /// <summary>The state in memory (loads the file on first use).</summary>
    public PollingState State => EnsureLoaded();

    public IDisposable AcquireLock() => _stateStore.AcquireLock();

    public string NoBaselineMessage =>
        "No baseline has been recorded, so NOTHING is read or sent. Run 'VbhSync.exe baseline' (the website already has the catalogue) "
        + "or 'VbhSync.exe catchup' (send every product once). State file: " + _stateStore.Location;

    private PollingState EnsureLoaded()
    {
        if (_state != null) return _state;
        var load = _stateStore.Load();
        _state = load.State;
        LoadStatus = load.Status;
        switch (load.Status)
        {
            case StateLoadStatus.Loaded:
                _log.Info("Polling state loaded: " + _state.Settled.Count + " products, " + _state.Dead.Count + " dead letters, baseline "
                    + (_state.BaselineAtUtc.HasValue ? _state.BaselineAtUtc.Value.ToString("yyyy-MM-dd HH:mm") + " UTC (" + _state.BaselineKind + ")" : "none") + ".");
                break;
            case StateLoadStatus.Missing:
                _log.Warn(load.Message + " There is no baseline.");
                break;
            case StateLoadStatus.RestoredFromBackup:
                _log.Warn(load.Message!);
                break;
            default:
                _log.Error(load.Message!);
                break;
        }
        return _state;
    }

    // ---------------------------------------------------------------------------------------- a round

    /// <summary>
    /// One polling round. <paramref name="forceFull"/> skips the probe gate (used by --once and dry runs).
    /// <paramref name="dryRun"/> reads and plans only: nothing is sent and nothing is written (no state, no lock).
    /// </summary>
    public async Task<PollResult> RunRoundAsync(bool forceFull, bool dryRun, CancellationToken ct)
    {
        var state = EnsureLoaded();
        var r = new PollResult { DryRun = dryRun };
        if (!state.HasBaseline)
        {
            r.Outcome = PollOutcome.NoBaseline;
            r.Message = NoBaselineMessage;
            return r;
        }

        var now = _clock.UtcNow;
        r.Probe = await _source.ReadProbeAsync(ct).ConfigureAwait(false);
        var last = state.LastFullScanAtUtc;
        var fullDue = last == null || now < last.Value || now - last.Value >= _options.FullScanInterval;
        if (!forceFull && !dryRun && !fullDue && state.LastProbe == r.Probe)
        {
            r.Outcome = PollOutcome.Unchanged;
            return r;
        }

        var hashes = await _source.ReadHashesAsync(ct).ConfigureAwait(false);
        r.FullScanRan = true;
        r.Tracked = hashes.Count;
        if (hashes.Count == 0 && state.Settled.Count > 0)
        {
            r.Outcome = PollOutcome.Anomaly;
            r.Message = "the database returned no products but " + state.Settled.Count + " are tracked; assuming a wrong database or a reload in progress, so nothing was changed or sent";
            return r;
        }

        var diff = Diff(state, hashes, now);
        r.Created = diff.Created;
        r.Updated = diff.Updated;
        r.Unchanged = diff.Unchanged;
        r.Parked = diff.Parked;
        r.Removed = diff.Removed.Count;
        r.Deferred = diff.Deferred;
        if (dryRun)
        {
            r.Outcome = PollOutcome.DryRun;
            return r;
        }

        // Deleted products are never sent; they just leave the state.
        Forget(state, diff.Removed);
        state.LastProbe = null;          // forget the probe until this round finished cleanly
        state.LastFullScanAtUtc = now;
        state.Dirty = true;

        if (diff.Pending.Count == 0)
        {
            r.Outcome = PollOutcome.Synced;
            state.LastProbe = r.Probe;
            Persist(state);
            return r;
        }

        var store = await SendAsync(diff.Pending, r, state, ct).ConfigureAwait(false);
        r.Unresolved = store.UnresolvedCount;
        if (r.Outcome == PollOutcome.Synced && r.Unresolved == 0 && r.Deferred == 0)
        {
            state.LastProbe = r.Probe;
            state.Dirty = true;
        }
        Persist(state);
        return r;
    }

    private sealed class DiffResult
    {
        public List<PendingProduct> Pending { get; } = new List<PendingProduct>();
        public List<long> Removed { get; } = new List<long>();
        public int Created, Updated, Unchanged, Parked, Deferred;
    }

    private DiffResult Diff(PollingState state, Dictionary<long, HashValue> hashes, DateTime now)
    {
        var d = new DiffResult();
        var all = new List<PendingProduct>();
        foreach (var kv in hashes)
        {
            bool created;
            if (state.Settled.TryGetValue(kv.Key, out var stored))
            {
                if (stored == kv.Value)
                {
                    d.Unchanged++;
                    continue;
                }
                created = false;
            }
            else created = true;

            if (state.Dead.TryGetValue(kv.Key, out var dead) && dead.Hash == kv.Value)
            {
                var age = now - dead.AtUtc;
                if (age >= TimeSpan.Zero && age < _options.DeadRetryAfter)
                {
                    d.Parked++;
                    continue;
                }
            }
            all.Add(new PendingProduct(kv.Key, kv.Value, created));
            if (created) d.Created++; else d.Updated++;
        }

        foreach (var id in state.Settled.Keys) if (!hashes.ContainsKey(id)) d.Removed.Add(id);
        foreach (var id in state.Dead.Keys) if (!hashes.ContainsKey(id) && !state.Settled.ContainsKey(id)) d.Removed.Add(id);
        foreach (var id in state.Attempts.Keys) if (!hashes.ContainsKey(id) && !state.Settled.ContainsKey(id) && !state.Dead.ContainsKey(id)) d.Removed.Add(id);

        all.Sort((a, b) => a.ProductId.CompareTo(b.ProductId));
        d.Deferred = Math.Max(0, all.Count - _options.MaxPerCycle);
        d.Pending.AddRange(all.Take(_options.MaxPerCycle));
        return d;
    }

    private static void Forget(PollingState state, IEnumerable<long> ids)
    {
        foreach (var id in ids)
        {
            state.Settled.Remove(id);
            state.Dead.Remove(id);
            state.Attempts.Remove(id);
        }
    }

    /// <summary>Runs the engine over the pending list until it is exhausted, saving the state after every cycle.</summary>
    private async Task<PollingChangeStore> SendAsync(IReadOnlyList<PendingProduct> pending, PollResult r, PollingState state, CancellationToken ct)
    {
        var store = new PollingChangeStore(_reader, state, _clock, pending);
        var engine = new SyncEngine(store, _api, _log, _engineOptions);
        r.Outcome = PollOutcome.Synced;
        try
        {
            while (true)
            {
                var c = await engine.RunCycleAsync(false, ct).ConfigureAwait(false);
                r.ItemsSent += c.ItemsSent;
                r.Settled += c.LogRowsDeleted;
                r.DeadLettered += c.LogRowsDeadLettered;
                r.Retried += c.LogRowsRetried;
                r.Left += c.LogRowsLeft;
                foreach (var kv in c.StatusCounts)
                {
                    r.StatusCounts.TryGetValue(kv.Key, out var n);
                    r.StatusCounts[kv.Key] = n + kv.Value;
                }
                if (state.Dirty) _stateStore.Save(state);
                if (c.Outcome == CycleOutcome.Empty) break;
                if (!c.Succeeded)
                {
                    r.Outcome = c.Outcome == CycleOutcome.ConfigError ? PollOutcome.ConfigError : PollOutcome.TransientError;
                    r.Message = c.Message;
                    break;
                }
            }
        }
        catch
        {
            TrySave(state);   // keep what was settled so far, then let the caller see the error
            throw;
        }
        return store;
    }

    private void Persist(PollingState state)
    {
        if (state.Dirty) _stateStore.Save(state);
    }

    private void TrySave(PollingState state)
    {
        try
        {
            Persist(state);
        }
        catch (Exception ex)
        {
            _log.Error("Could not save the polling state after an error.", ex);
        }
    }

    // ---------------------------------------------------------------------------------------- baseline

    /// <summary>
    /// Records the current hashes as settled WITHOUT sending anything (install day: the website was already filled).
    /// Refuses when a baseline exists unless <paramref name="force"/>, because it hides every difference found so far.
    /// </summary>
    public async Task<PollResult> BaselineAsync(bool dryRun, bool force, CancellationToken ct)
    {
        var state = EnsureLoaded();
        var r = new PollResult { DryRun = dryRun };
        if (state.HasBaseline && !force)
        {
            r.Outcome = PollOutcome.Refused;
            r.Message = "a baseline was already recorded on " + state.BaselineAtUtc!.Value.ToString("yyyy-MM-dd HH:mm") + " UTC (" + state.BaselineKind
                + "). Recording another one hides every difference found since; add --force if you really want that";
            return r;
        }

        r.Probe = await _source.ReadProbeAsync(ct).ConfigureAwait(false);
        var hashes = await _source.ReadHashesAsync(ct).ConfigureAwait(false);
        r.FullScanRan = true;
        r.Tracked = hashes.Count;
        if (hashes.Count == 0)
        {
            r.Outcome = PollOutcome.Refused;
            r.Message = "the database returned no products with a barcode; is this the billing database?";
            return r;
        }
        if (dryRun)
        {
            r.Outcome = PollOutcome.DryRun;
            r.Message = hashes.Count + " products would be recorded as already synced; nothing would be sent";
            return r;
        }

        state.Settled.Clear();
        foreach (var kv in hashes) state.Settled[kv.Key] = kv.Value;
        state.Attempts.Clear();
        state.Dead.Clear();
        var now = _clock.UtcNow;
        state.BaselineAtUtc = now;
        state.BaselineKind = PollingState.KindBaseline;
        state.CatchupStartedAtUtc = null;
        state.LastFullScanAtUtc = now;
        state.LastProbe = r.Probe;
        state.Dirty = true;
        Persist(state);
        r.Outcome = PollOutcome.Done;
        r.Message = hashes.Count + " products recorded as already synced; nothing was sent";
        return r;
    }

    // ---------------------------------------------------------------------------------------- catchup

    /// <summary>
    /// Sends EVERY tracked product once, as "created" with the full payload (the website only updates stock for barcodes it
    /// knows and inserts the rest as inactive, so this is safe), then records the baseline. Without a baseline it is resumable:
    /// products answered by an earlier unfinished run are skipped. With a baseline it needs <paramref name="force"/> and starts over.
    /// <paramref name="limit"/> stops after that many products; the baseline is recorded only when nothing is left.
    /// </summary>
    public async Task<PollResult> CatchupAsync(bool dryRun, bool force, int? limit, CancellationToken ct)
    {
        var state = EnsureLoaded();
        var r = new PollResult { DryRun = dryRun };
        if (state.HasBaseline && !force)
        {
            r.Outcome = PollOutcome.Refused;
            r.Message = "a baseline already exists (" + state.BaselineKind + ", " + state.BaselineAtUtc!.Value.ToString("yyyy-MM-dd HH:mm")
                + " UTC); the normal loop already sends new and changed products. Add --force to send every product again";
            return r;
        }

        var now = _clock.UtcNow;
        r.Probe = await _source.ReadProbeAsync(ct).ConfigureAwait(false);
        var hashes = await _source.ReadHashesAsync(ct).ConfigureAwait(false);
        r.FullScanRan = true;
        r.Tracked = hashes.Count;
        if (hashes.Count == 0)
        {
            r.Outcome = PollOutcome.Refused;
            r.Message = "the database returned no products with a barcode; is this the billing database?";
            return r;
        }

        var resume = !state.HasBaseline && state.CatchupStartedAtUtc.HasValue;
        var todo = new List<PendingProduct>();
        foreach (var kv in hashes.OrderBy(k => k.Key))
        {
            if (resume)
            {
                if (state.Settled.TryGetValue(kv.Key, out var s) && s == kv.Value) { r.Unchanged++; continue; }
                if (state.Dead.TryGetValue(kv.Key, out var d) && d.Hash == kv.Value) { r.Parked++; continue; }
            }
            todo.Add(new PendingProduct(kv.Key, kv.Value, created: true));
        }
        r.Created = todo.Count;
        var take = limit.HasValue ? Math.Min(limit.Value, todo.Count) : todo.Count;
        r.Deferred = todo.Count - take;
        if (dryRun)
        {
            r.Outcome = PollOutcome.DryRun;
            r.Message = take + " products would be sent as 'created'" + (resume ? " (an unfinished catchup is resumed)" : "") + "; the baseline would be recorded "
                + (r.Deferred == 0 ? "afterwards" : "only after the remaining " + r.Deferred + " were sent");
            return r;
        }

        if (!state.HasBaseline && state.CatchupStartedAtUtc == null) state.CatchupStartedAtUtc = now;
        state.LastProbe = null;
        state.Dirty = true;

        var batch = todo.Take(take).ToList();
        var unresolved = 0;
        r.Outcome = PollOutcome.Synced;
        // Products the website answered with 'error' are retried until they are answered or dead-lettered (maxAttempts rounds at most).
        for (var round = 0; round < Math.Max(1, _engineOptions.MaxAttempts) && batch.Count > 0; round++)
        {
            var store = await SendAsync(batch, r, state, ct).ConfigureAwait(false);
            if (r.Outcome != PollOutcome.Synced)
            {
                unresolved = store.UnresolvedCount;
                break;
            }
            batch = store.Unresolved.ToList();
            unresolved = batch.Count;
        }
        r.Unresolved = unresolved;

        if (r.Outcome == PollOutcome.Synced && r.Deferred == 0 && unresolved == 0)
        {
            Forget(state, state.Settled.Keys.Concat(state.Dead.Keys).Where(id => !hashes.ContainsKey(id)).ToList());
            state.BaselineAtUtc = now;
            state.BaselineKind = PollingState.KindCatchup;
            state.CatchupStartedAtUtc = null;
            state.LastFullScanAtUtc = now;
            state.LastProbe = r.Probe;
            state.Dirty = true;
            r.Outcome = PollOutcome.Done;
            r.Message = "every product was sent; the baseline is recorded";
        }
        else if (r.Outcome == PollOutcome.Synced)
        {
            r.Outcome = PollOutcome.Partial;
            r.Message = (r.Deferred > 0 ? r.Deferred + " products were not sent (--limit). " : "") + (unresolved > 0 ? unresolved + " products are still retrying. " : "")
                + "Run 'VbhSync.exe catchup' again to continue; the baseline is recorded when nothing is left";
        }
        Persist(state);
        return r;
    }
}
