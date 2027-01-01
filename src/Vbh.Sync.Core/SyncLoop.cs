using System;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Core;

public sealed class SyncLoopOptions
{
    public TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan DebounceMax { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan SafetyPoll { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>Safety valve: maximum cycles per drain before yielding to the wait.</summary>
    public int MaxCyclesPerDrain { get; set; } = 1000;
}

/// <summary>
/// The long-running service loop:
///   start: reset Pending, health check, drain until empty;
///   repeat: wait for the doorbell (or the safety-poll timeout), debounce, drain until empty.
/// After each successful drain the optional <see cref="ReconcileScheduler"/> may run the nightly reconcile
/// (so it starts within one safety-poll interval of its scheduled time).
/// Every exception is logged and followed by a backoff; only cancellation ends the loop.
/// </summary>
public sealed class SyncLoop
{
    private readonly ISyncEngine _engine;
    private readonly IWakeSource _wake;
    private readonly ISyncLog _log;
    private readonly IClock _clock;
    private readonly Backoff _backoff;
    private readonly SyncLoopOptions _options;
    private readonly ReconcileScheduler? _reconcile;

    public SyncLoop(ISyncEngine engine, IWakeSource wake, ISyncLog log, IClock clock, Backoff backoff, SyncLoopOptions options,
        ReconcileScheduler? reconcile = null)
    {
        _reconcile = reconcile;
        _engine = engine;
        _wake = wake;
        _log = log;
        _clock = clock;
        _backoff = backoff;
        _options = options;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _log.Info("Sync loop starting (debounce " + _options.Debounce.TotalSeconds + " s, safety poll " + _options.SafetyPoll.TotalMinutes + " min).");
        var needStartup = true;
        var needDrain = true;
        var needHealth = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (needStartup)
                {
                    await _wake.ResetPendingAsync(ct).ConfigureAwait(false);
                    needStartup = false;
                }
                if (needHealth)
                {
                    await RunHealthCheckAsync(ct).ConfigureAwait(false);
                    needHealth = false;
                }
                if (needDrain)
                {
                    if (!await DrainAsync(ct).ConfigureAwait(false))
                    {
                        await BackoffDelayAsync(ct).ConfigureAwait(false);
                        continue; // retry the drain, do not wait for a wake
                    }
                    _backoff.Reset();
                    needDrain = false;
                }

                // Idle and fully drained: the only moment the nightly reconcile may start, so it never overlaps
                // a drain. It only appends to the change log; if it did, drain those rows right away.
                if (_reconcile != null && await _reconcile.TryRunIfDueAsync(ct).ConfigureAwait(false))
                {
                    needDrain = true;
                    continue;
                }

                var woke = await _wake.WaitForWakeAsync(_options.SafetyPoll, ct).ConfigureAwait(false);
                if (woke == WakeResult.Woke)
                {
                    await DebounceAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    // Timeouts are a good moment to re-arm the doorbell and re-check the queue.
                    await _wake.ResetPendingAsync(ct).ConfigureAwait(false);
                    needHealth = true;
                }
                needDrain = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Error("Sync loop error; will retry after backoff.", ex);
                needStartup = true;
                needHealth = true;
                needDrain = true;
                try
                {
                    await BackoffDelayAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        _log.Info("Sync loop stopped.");
    }

    /// <summary>Runs cycles until the log is empty. False when a cycle hit a config/transient error.</summary>
    public async Task<bool> DrainAsync(CancellationToken ct)
    {
        for (var i = 0; i < _options.MaxCyclesPerDrain; i++)
        {
            var r = await _engine.RunCycleAsync(false, ct).ConfigureAwait(false);
            if (r.Outcome != CycleOutcome.Empty) _log.Info("Cycle " + r);
            if (!r.Succeeded) return false;
            if (!r.AnyMore) return true;
        }
        _log.Warn("Drain stopped after " + _options.MaxCyclesPerDrain + " cycles; continuing after the next wait.");
        return true;
    }

    /// <summary>Waits until no wake arrives for <c>Debounce</c>, bounded by <c>DebounceMax</c>.</summary>
    private async Task DebounceAsync(CancellationToken ct)
    {
        if (_options.Debounce <= TimeSpan.Zero) return;
        var deadline = _clock.UtcNow + _options.DebounceMax;
        while (true)
        {
            var remaining = deadline - _clock.UtcNow;
            if (remaining <= TimeSpan.Zero) return;
            var wait = remaining < _options.Debounce ? remaining : _options.Debounce;
            var again = await _wake.WaitForWakeAsync(wait, ct).ConfigureAwait(false);
            if (again == WakeResult.TimedOut) return;
        }
    }

    private async Task RunHealthCheckAsync(CancellationToken ct)
    {
        var h = await _wake.CheckHealthAsync(ct).ConfigureAwait(false);
        foreach (var w in h.Warnings) _log.Warn(w);
    }

    private Task BackoffDelayAsync(CancellationToken ct)
    {
        var d = _backoff.Next();
        _log.Info("Backing off for " + Math.Round(d.TotalSeconds, 1) + " s.");
        return _clock.Delay(d, ct);
    }
}
