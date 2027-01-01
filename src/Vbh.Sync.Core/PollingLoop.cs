using System;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Core;

/// <summary>
/// The service loop of polling mode: every <see cref="PollingOptions.Interval"/> one <see cref="PollingSyncer.RunRoundAsync"/>.
/// Errors never end the loop (they are logged and followed by a backoff); only cancellation does.
/// Without a baseline it sends nothing and repeats one clear warning per interval.
/// </summary>
public sealed class PollingLoop
{
    private readonly PollingSyncer _syncer;
    private readonly ISyncLog _log;
    private readonly IClock _clock;
    private readonly Backoff _backoff;
    private readonly PollingOptions _options;

    public PollingLoop(PollingSyncer syncer, ISyncLog log, IClock clock, Backoff backoff, PollingOptions options)
    {
        _syncer = syncer;
        _log = log;
        _clock = clock;
        _backoff = backoff;
        _options = options;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _log.Info("Polling loop starting (every " + _options.Interval.TotalSeconds + " s, full pass at least every " + _options.FullScanInterval.TotalMinutes
            + " min, at most " + _options.MaxPerCycle + " products per round). The billing database is only read.");
        IDisposable? stateLock = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = _options.Interval;
                try
                {
                    // The lock keeps a console command (baseline, catchup, --once) from writing the same state file.
                    stateLock ??= _syncer.AcquireLock();
                    var r = await _syncer.RunRoundAsync(false, false, ct).ConfigureAwait(false);
                    switch (r.Outcome)
                    {
                        case PollOutcome.Unchanged:
                            _backoff.Reset();
                            break;
                        case PollOutcome.NoBaseline:
                            _log.Warn(r.Message ?? "no baseline");
                            break;
                        case PollOutcome.Anomaly:
                            _log.Warn("Polling round: " + r.Message);
                            break;
                        case PollOutcome.ConfigError:
                        case PollOutcome.TransientError:
                            _log.Info("Polling round " + r);
                            delay = Max(delay, _backoff.Next());
                            _log.Info("Backing off for " + Math.Round(delay.TotalSeconds, 1) + " s.");
                            break;
                        default:
                            _backoff.Reset();
                            if (r.ItemsSent > 0 || r.Settled > 0 || r.DeadLettered > 0 || r.Removed > 0 || r.Deferred > 0) _log.Info("Polling round " + r);
                            break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (StateLockedException ex)
                {
                    _log.Error(ex.Message);
                    delay = Max(delay, _backoff.Next());
                }
                catch (Exception ex)
                {
                    _log.Error("Polling round failed; will retry after backoff.", ex);
                    delay = Max(delay, _backoff.Next());
                }

                try
                {
                    await _clock.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            stateLock?.Dispose();
        }
        _log.Info("Polling loop stopped.");
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
