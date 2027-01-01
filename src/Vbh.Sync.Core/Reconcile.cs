using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Core;

/// <summary>Bookkeeping of the nightly reconcile, kept in dbo.VBH_Sync_State (UTC).</summary>
public sealed class ReconcileState
{
    /// <summary>When the baseline was taken; null = no baseline, so the reconcile must not run.</summary>
    public DateTime? BaselineAtUtc { get; set; }
    /// <summary>When the last successful reconcile (or baseline) finished; null = never.</summary>
    public DateTime? LastRunAtUtc { get; set; }
    /// <summary>Rows in dbo.VBH_Sync_Hash (for `check` and the logs).</summary>
    public long TrackedProducts { get; set; }
}

/// <summary>The one result row of dbo.VBH_Reconcile.</summary>
public sealed class ReconcileResult
{
    public string Mode { get; set; } = "reconcile";
    public bool DryRun { get; set; }
    /// <summary>Products the service can send (valid barcode) right now.</summary>
    public int Tracked { get; set; }
    /// <summary>Products with no stored hash: enqueued as "created".</summary>
    public int Missing { get; set; }
    /// <summary>Products whose hash differs from the stored one: enqueued as "updated".</summary>
    public int Changed { get; set; }
    /// <summary>Stored hashes of products that no longer exist or have no usable barcode (removed, never sent).</summary>
    public int Removed { get; set; }
    /// <summary>Differing products that already wait in the change log (left alone).</summary>
    public int SkippedPending { get; set; }
    /// <summary>Rows put into the change log (or that a dry run would put there).</summary>
    public int Enqueued { get; set; }
    /// <summary>Differences left for the next run because of the batch cap.</summary>
    public int Remaining { get; set; }

    public bool IsBaseline => string.Equals(Mode, "baseline", StringComparison.OrdinalIgnoreCase);

    public override string ToString()
    {
        var prefix = DryRun ? "[dry run] " : "";
        if (IsBaseline)
            return prefix + "baseline: " + Tracked + " products " + (DryRun ? "would be recorded" : "recorded") + " as in sync; nothing enqueued.";
        return prefix + "reconcile: tracked=" + Tracked + " new=" + Missing + " changed=" + Changed
            + " removed=" + Removed + " alreadyPending=" + SkippedPending
            + " | " + (DryRun ? "would enqueue=" : "enqueued=") + Enqueued + " remaining=" + Remaining;
    }
}

/// <summary>Access to dbo.VBH_Reconcile and the reconcile bookkeeping (implemented by SqlChangeStore).</summary>
public interface IReconcileStore
{
    Task<ReconcileState> GetStateAsync(CancellationToken ct);

    /// <summary>EXEC dbo.VBH_Reconcile: enqueue at most <paramref name="maxEnqueue"/> differing products. Throws when there is no baseline.</summary>
    Task<ReconcileResult> ReconcileAsync(int maxEnqueue, bool dryRun, CancellationToken ct);

    /// <summary>EXEC dbo.VBH_Reconcile @Mode = 'baseline': record the current hashes, enqueue nothing. Throws when a baseline exists and <paramref name="force"/> is false.</summary>
    Task<ReconcileResult> BaselineAsync(bool dryRun, bool force, CancellationToken ct);
}

public sealed class ReconcileOptions
{
    public const string DefaultTimeOfDay = "03:00";
    public const int DefaultMaxEnqueue = 5000;
    /// <summary>After a failed run, wait this long before trying again (the schedule is otherwise "due" on every pass).</summary>
    public static readonly TimeSpan FailureRetry = TimeSpan.FromHours(1);

    public bool Enabled { get; set; } = true;
    /// <summary>Local time of day at which the nightly run becomes due.</summary>
    public TimeSpan TimeOfDay { get; set; } = TimeSpan.FromHours(3);
    /// <summary>Most products one run may put into the change log.</summary>
    public int MaxEnqueue { get; set; } = DefaultMaxEnqueue;

    /// <summary>Parses "H:mm" / "HH:mm" (24 h). False for anything else, including "24:00".</summary>
    public static bool TryParseTimeOfDay(string? text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!TimeSpan.TryParseExact(text!.Trim(), new[] { "h\\:mm", "hh\\:mm" }, CultureInfo.InvariantCulture, out var ts)) return false;
        if (ts < TimeSpan.Zero || ts >= TimeSpan.FromDays(1)) return false;
        value = ts;
        return true;
    }
}

public enum ReconcileDecision
{
    /// <summary>reconcile.enabled is false.</summary>
    Disabled,
    /// <summary>Already ran since the latest scheduled time.</summary>
    NotDue,
    /// <summary>Due, but no baseline exists: the job refuses to run until `reconcile --baseline` was done.</summary>
    NoBaseline,
    Run,
}

/// <summary>Pure schedule arithmetic (local times in, local times out) so it is easy to test.</summary>
public static class ReconcileSchedule
{
    /// <summary>The most recent scheduled moment that is not after <paramref name="nowLocal"/>: today at the time of day, or yesterday's when it has not been reached yet.</summary>
    public static DateTime LatestTarget(DateTime nowLocal, TimeSpan timeOfDay)
    {
        var target = nowLocal.Date + timeOfDay;
        return target > nowLocal ? target.AddDays(-1) : target;
    }

    /// <summary>
    /// Due when it never ran, or when the last run is older than the latest scheduled moment.
    /// That gives "at most once per day" (a run after today's target is not due again until tomorrow's),
    /// and catches up a night the PC was off (the next pass after start-up is due at once).
    /// </summary>
    public static bool IsDue(DateTime nowLocal, TimeSpan timeOfDay, DateTime? lastRunLocal)
    {
        if (lastRunLocal == null) return true;
        return lastRunLocal.Value < LatestTarget(nowLocal, timeOfDay);
    }

    /// <param name="lastRunLocal">When the last successful run or baseline finished, in local time; null = never.</param>
    /// <param name="hasBaseline">False until `reconcile --baseline` was done.</param>
    public static ReconcileDecision Decide(ReconcileOptions options, DateTime nowLocal, bool hasBaseline, DateTime? lastRunLocal)
    {
        if (!options.Enabled) return ReconcileDecision.Disabled;
        // Without a baseline there is no meaningful "last run": treat it as never, so the job is due on
        // every pass and the (once per day) warning is shown.
        if (!IsDue(nowLocal, options.TimeOfDay, hasBaseline ? lastRunLocal : null)) return ReconcileDecision.NotDue;
        if (!hasBaseline) return ReconcileDecision.NoBaseline;
        return ReconcileDecision.Run;
    }
}

/// <summary>
/// Decides, once per loop pass, whether the nightly reconcile runs, and runs it. It is called by
/// <see cref="SyncLoop"/> only after a drain succeeded and the loop is idle, on the loop's own thread,
/// so it can never overlap a normal drain. It only ever writes into the change log (through
/// dbo.VBH_Reconcile); the normal drain then does the sending, retrying and dead-lettering.
/// </summary>
public sealed class ReconcileScheduler
{
    private readonly IReconcileStore _store;
    private readonly ISyncLog _log;
    private readonly IClock _clock;
    private readonly ReconcileOptions _options;
    private readonly Func<DateTime, DateTime> _toLocal;
    private DateTime? _retryAfterUtc;
    private DateTime? _noBaselineWarnedForTarget;
    private DateTime? _ranForTarget;   // in-memory guard: one run per scheduled day even if the database row could not be read back

    /// <param name="toLocal">Converts a UTC instant to the local time the schedule is written in (default: the PC's time zone).</param>
    public ReconcileScheduler(IReconcileStore store, ISyncLog log, IClock clock, ReconcileOptions options, Func<DateTime, DateTime>? toLocal = null)
    {
        _store = store;
        _log = log;
        _clock = clock;
        _options = options;
        _toLocal = toLocal ?? (utc => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime());
    }

    /// <summary>
    /// Runs the reconcile when it is due. Returns true when it put rows into the change log, so the
    /// caller should drain now. Never throws except for cancellation; failures are logged and retried
    /// after <see cref="ReconcileOptions.FailureRetry"/>.
    /// </summary>
    public async Task<bool> TryRunIfDueAsync(CancellationToken ct)
    {
        if (!_options.Enabled) return false;
        var nowUtc = _clock.UtcNow;
        var nowLocal = _toLocal(nowUtc);
        // After a failure stay away from the database (no state read, no log spam) until the retry time.
        if (_retryAfterUtc.HasValue && nowUtc < _retryAfterUtc.Value) return false;
        var target = ReconcileSchedule.LatestTarget(nowLocal, _options.TimeOfDay);
        if (_ranForTarget == target) return false;
        try
        {
            var state = await _store.GetStateAsync(ct).ConfigureAwait(false);
            var lastLocal = state.LastRunAtUtc.HasValue ? _toLocal(state.LastRunAtUtc.Value) : (DateTime?)null;
            switch (ReconcileSchedule.Decide(_options, nowLocal, state.BaselineAtUtc != null, lastLocal))
            {
                case ReconcileDecision.Disabled:
                case ReconcileDecision.NotDue:
                    return false;
                case ReconcileDecision.NoBaseline:
                    WarnNoBaselineOncePerDay(nowLocal);
                    return false;
            }

            _log.Info("Nightly reconcile starting (at most " + _options.MaxEnqueue + " products).");
            var result = await _store.ReconcileAsync(_options.MaxEnqueue, false, ct).ConfigureAwait(false);
            _retryAfterUtc = null;
            _ranForTarget = target;
            _log.Info("Nightly reconcile finished: " + result);
            if (result.Remaining > 0)
                _log.Warn("Nightly reconcile: " + result.Remaining + " more product(s) differ and were left for the next run (batch cap " + _options.MaxEnqueue + "). "
                    + "Run 'VbhSync.exe reconcile' to process another batch now.");
            return result.Enqueued > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _retryAfterUtc = nowUtc + ReconcileOptions.FailureRetry;
            _log.Error("Nightly reconcile failed; it will be retried in " + (int)ReconcileOptions.FailureRetry.TotalMinutes
                + " minutes. (Is the database upgraded with the current sql/install.sql and create-sync-login.sql?)", ex);
            return false;
        }
    }

    private void WarnNoBaselineOncePerDay(DateTime nowLocal)
    {
        var target = ReconcileSchedule.LatestTarget(nowLocal, _options.TimeOfDay);
        if (_noBaselineWarnedForTarget == target) return;
        _noBaselineWarnedForTarget = target;
        _log.Warn("Nightly reconcile is enabled but has NO BASELINE, so it will not run. After the website is in sync with the database, "
            + "run 'VbhSync.exe reconcile --baseline' once (see README). Set reconcile.enabled to false to silence this warning.");
    }
}
