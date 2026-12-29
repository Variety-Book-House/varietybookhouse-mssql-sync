using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class BackoffTests
{
    [Fact]
    public void Doubles_from_5s_and_caps_at_5min_without_jitter()
    {
        var b = new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), jitter: 0);
        var secs = Enumerable.Range(0, 9).Select(_ => b.Next().TotalSeconds).ToArray();
        Assert.Equal(new double[] { 5, 10, 20, 40, 80, 160, 300, 300, 300 }, secs);
    }

    [Fact]
    public void Reset_starts_over()
    {
        var b = new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), jitter: 0);
        b.Next(); b.Next(); b.Next();
        b.Reset();
        Assert.Equal(5, b.Next().TotalSeconds);
    }

    [Fact]
    public void Jitter_stays_within_20_percent_and_never_exceeds_cap()
    {
        var rng = new Random(42);
        var b = new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2, () => rng.NextDouble());
        var expected = new double[] { 5, 10, 20, 40, 80, 160, 300, 300 };
        foreach (var e in expected)
        {
            var d = b.Next().TotalSeconds;
            Assert.InRange(d, e * 0.8 - 0.001, Math.Min(e * 1.2, 300) + 0.001);
        }
    }

    [Fact]
    public void Extreme_jitter_values_are_bounded()
    {
        var low = new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2, () => 0.0);
        Assert.Equal(4, low.Next().TotalSeconds, 3);
        var high = new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2, () => 0.9999);
        for (var i = 0; i < 10; i++) high.Next();
        Assert.True(high.Next() <= TimeSpan.FromMinutes(5));
    }
}

public class SyncLoopTests
{
    private sealed class ScriptedEngine : ISyncEngine
    {
        public Queue<Func<CycleResult>> Script { get; } = new Queue<Func<CycleResult>>();
        public int Calls;
        public Task<CycleResult> RunCycleAsync(bool dryRun, CancellationToken ct)
        {
            Calls++;
            var r = Script.Count > 0 ? Script.Dequeue()() : new CycleResult { Outcome = CycleOutcome.Empty };
            return Task.FromResult(r);
        }
    }

    private sealed class ScriptedWake : IWakeSource
    {
        public Queue<Func<TimeSpan, WakeResult>> Script { get; } = new Queue<Func<TimeSpan, WakeResult>>();
        public List<TimeSpan> Waits { get; } = new List<TimeSpan>();
        public int Resets, Health;
        public Action? WhenEmpty { get; set; }

        public Task<WakeResult> WaitForWakeAsync(TimeSpan timeout, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Waits.Add(timeout);
            if (Script.Count == 0) { WhenEmpty?.Invoke(); ct.ThrowIfCancellationRequested(); return Task.FromResult(WakeResult.TimedOut); }
            return Task.FromResult(Script.Dequeue()(timeout));
        }

        public Task ResetPendingAsync(CancellationToken ct) { Resets++; return Task.CompletedTask; }

        public Task<HealthReport> CheckHealthAsync(CancellationToken ct)
        {
            Health++;
            var h = new HealthReport { BrokerEnabled = false, QueueExists = true, QueueReceiveEnabled = true };
            h.Warnings.Add("broker disabled");
            return Task.FromResult(h);
        }
    }

    private static readonly SyncLoopOptions Opts = new SyncLoopOptions
    {
        Debounce = TimeSpan.FromSeconds(5), DebounceMax = TimeSpan.FromSeconds(12), SafetyPoll = TimeSpan.FromMinutes(5),
    };

    [Fact]
    public async Task Startup_resets_checks_health_and_drains_then_waits()
    {
        var engine = new ScriptedEngine();
        engine.Script.Enqueue(() => new CycleResult { Outcome = CycleOutcome.Ok, AnyMore = true });
        engine.Script.Enqueue(() => new CycleResult { Outcome = CycleOutcome.Ok, AnyMore = false });
        var wake = new ScriptedWake();
        var log = new ListLog();
        using var cts = new CancellationTokenSource();
        wake.WhenEmpty = cts.Cancel;

        await new SyncLoop(engine, wake, log, new FakeClock(), new Backoff(), Opts).RunAsync(cts.Token);

        Assert.Equal(1, wake.Resets);
        Assert.Equal(1, wake.Health);
        Assert.Equal(2, engine.Calls);
        Assert.Equal(TimeSpan.FromMinutes(5), wake.Waits.Single());
        Assert.Contains(log.Lines, l => l.Contains("WARN broker disabled"));
    }

    [Fact]
    public async Task Wake_is_debounced_until_quiet_and_capped()
    {
        var engine = new ScriptedEngine();
        var wake = new ScriptedWake();
        var clock = new FakeClock();
        // wake; then two more wakes during debounce (each "takes" 4 s); then quiet.
        wake.Script.Enqueue(_ => WakeResult.Woke);
        wake.Script.Enqueue(t => { clock.UtcNow += TimeSpan.FromSeconds(4); return WakeResult.Woke; });
        wake.Script.Enqueue(t => { clock.UtcNow += TimeSpan.FromSeconds(4); return WakeResult.Woke; });
        wake.Script.Enqueue(t => { clock.UtcNow += t; return WakeResult.TimedOut; });
        using var cts = new CancellationTokenSource();
        wake.WhenEmpty = cts.Cancel;

        await new SyncLoop(engine, wake, new ListLog(), clock, new Backoff(), Opts).RunAsync(cts.Token);

        // safety poll, 5 s, 5 s, then only the remaining 4 s of the 12 s cap, then the next safety poll
        Assert.Equal(new[] { 300.0, 5, 5, 4, 300 }, wake.Waits.Select(w => w.TotalSeconds));
        Assert.Equal(2, engine.Calls); // startup drain + post-wake drain
    }

    [Fact]
    public async Task Failed_drain_backs_off_and_retries_without_waiting_for_wake()
    {
        var engine = new ScriptedEngine();
        engine.Script.Enqueue(() => new CycleResult { Outcome = CycleOutcome.TransientError });
        engine.Script.Enqueue(() => new CycleResult { Outcome = CycleOutcome.ConfigError });
        engine.Script.Enqueue(() => new CycleResult { Outcome = CycleOutcome.Empty });
        var wake = new ScriptedWake();
        var clock = new FakeClock();
        using var cts = new CancellationTokenSource();
        wake.WhenEmpty = cts.Cancel;

        await new SyncLoop(engine, wake, new ListLog(), clock, new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0), Opts).RunAsync(cts.Token);

        Assert.Equal(3, engine.Calls);
        Assert.Equal(new double[] { 5, 10 }, clock.Delays.Select(d => d.TotalSeconds));
        Assert.Single(wake.Waits);
    }

    [Fact]
    public async Task Exceptions_are_logged_and_the_loop_continues()
    {
        var engine = new ScriptedEngine();
        engine.Script.Enqueue(() => throw new InvalidOperationException("SQL down"));
        engine.Script.Enqueue(() => new CycleResult { Outcome = CycleOutcome.Empty });
        var wake = new ScriptedWake();
        var log = new ListLog();
        var clock = new FakeClock();
        using var cts = new CancellationTokenSource();
        wake.WhenEmpty = cts.Cancel;

        await new SyncLoop(engine, wake, log, clock, new Backoff(), Opts).RunAsync(cts.Token);

        Assert.Contains(log.Lines, l => l.StartsWith("ERROR") && l.Contains("SQL down"));
        Assert.Equal(2, engine.Calls);
        Assert.Equal(2, wake.Resets); // startup is redone after an error
        Assert.Single(clock.Delays);
    }

    [Fact]
    public async Task Timeout_resets_pending_and_rechecks_health()
    {
        var engine = new ScriptedEngine();
        var wake = new ScriptedWake();
        wake.Script.Enqueue(_ => WakeResult.TimedOut);
        using var cts = new CancellationTokenSource();
        wake.WhenEmpty = cts.Cancel;

        await new SyncLoop(engine, wake, new ListLog(), new FakeClock(), new Backoff(), Opts).RunAsync(cts.Token);

        Assert.Equal(2, wake.Resets);
        Assert.Equal(2, wake.Health);
        Assert.Equal(2, engine.Calls);
    }

    [Fact]
    public async Task Cancellation_during_backoff_ends_the_loop()
    {
        var engine = new ScriptedEngine();
        engine.Script.Enqueue(() => new CycleResult { Outcome = CycleOutcome.TransientError });
        using var cts = new CancellationTokenSource();
        var clock = new FakeClock { OnDelay = _ => cts.Cancel() };

        await new SyncLoop(engine, new ScriptedWake(), new ListLog(), clock, new Backoff(), Opts).RunAsync(cts.Token);

        Assert.Equal(1, engine.Calls);
    }
}
