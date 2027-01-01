using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class ReconcileScheduleTests
{
    private static readonly TimeSpan Three = TimeSpan.FromHours(3);
    private static DateTime T(int day, int hour, int minute = 0) => new DateTime(2026, 3, day, hour, minute, 0);

    [Fact]
    public void Latest_target_is_today_once_the_time_has_passed_and_yesterday_before_it()
    {
        Assert.Equal(T(10, 3), ReconcileSchedule.LatestTarget(T(10, 3), Three));       // exactly at the time
        Assert.Equal(T(10, 3), ReconcileSchedule.LatestTarget(T(10, 14, 30), Three));
        Assert.Equal(T(9, 3), ReconcileSchedule.LatestTarget(T(10, 2, 59), Three));    // not reached yet: yesterday's
        Assert.Equal(T(9, 3), ReconcileSchedule.LatestTarget(T(10, 0, 0), Three));
    }

    [Fact]
    public void A_time_of_day_of_23_30_is_handled_across_midnight()
    {
        var t = new TimeSpan(23, 30, 0);
        Assert.Equal(T(9, 23, 30), ReconcileSchedule.LatestTarget(T(10, 0, 5), t));
        Assert.Equal(T(10, 23, 30), ReconcileSchedule.LatestTarget(T(10, 23, 45), t));
    }

    [Fact]
    public void Never_run_is_always_due()
    {
        Assert.True(ReconcileSchedule.IsDue(T(10, 1), Three, null));
        Assert.True(ReconcileSchedule.IsDue(T(10, 4), Three, null));
    }

    [Fact]
    public void Runs_once_per_day_at_most()
    {
        // ran at 03:00:10 today: not due again for the rest of the day
        var last = new DateTime(2026, 3, 10, 3, 0, 10);
        Assert.False(ReconcileSchedule.IsDue(T(10, 3, 5), Three, last));
        Assert.False(ReconcileSchedule.IsDue(T(10, 23, 59), Three, last));
        Assert.False(ReconcileSchedule.IsDue(T(11, 2, 59), Three, last));
        Assert.True(ReconcileSchedule.IsDue(T(11, 3, 0), Three, last));
    }

    [Fact]
    public void A_run_before_the_scheduled_time_does_not_count_for_that_day()
    {
        // last run yesterday at 10:00 (a console run); today at 03:00 the night job is due
        Assert.True(ReconcileSchedule.IsDue(T(10, 3, 0), Three, T(9, 10)));
        Assert.False(ReconcileSchedule.IsDue(T(10, 2, 0), Three, T(9, 10)));   // yesterday's 03:00 is covered by that run
    }

    [Fact]
    public void A_missed_night_is_caught_up_on_the_next_pass()
    {
        // the PC was off: last run two nights ago; switched on at 09:30
        Assert.True(ReconcileSchedule.IsDue(T(10, 9, 30), Three, T(8, 3, 1)));
        // or switched on at 01:00, before tonight's time: yesterday's missed run is due now
        Assert.True(ReconcileSchedule.IsDue(T(10, 1, 0), Three, T(8, 3, 1)));
    }

    [Fact]
    public void Decide_covers_every_outcome()
    {
        var on = new ReconcileOptions { Enabled = true, TimeOfDay = Three };
        var off = new ReconcileOptions { Enabled = false, TimeOfDay = Three };
        Assert.Equal(ReconcileDecision.Disabled, ReconcileSchedule.Decide(off, T(10, 4), true, null));
        Assert.Equal(ReconcileDecision.NotDue, ReconcileSchedule.Decide(on, T(10, 4), true, T(10, 3, 1)));
        Assert.Equal(ReconcileDecision.Run, ReconcileSchedule.Decide(on, T(10, 4), true, T(9, 3, 1)));
        Assert.Equal(ReconcileDecision.NoBaseline, ReconcileSchedule.Decide(on, T(10, 4), false, null));
        // without a baseline a stale "last run" must not make it look not-due
        Assert.Equal(ReconcileDecision.NoBaseline, ReconcileSchedule.Decide(on, T(10, 4), false, T(10, 3, 30)));
    }

    [Theory]
    [InlineData("03:00", 3, 0, true)]
    [InlineData("3:05", 3, 5, true)]
    [InlineData("23:59", 23, 59, true)]
    [InlineData("00:00", 0, 0, true)]
    [InlineData("24:00", 0, 0, false)]
    [InlineData("25:10", 0, 0, false)]
    [InlineData("03:60", 0, 0, false)]
    [InlineData("3", 0, 0, false)]
    [InlineData("03:00:00", 0, 0, false)]
    [InlineData("noon", 0, 0, false)]
    [InlineData("", 0, 0, false)]
    [InlineData(null, 0, 0, false)]
    public void Time_of_day_parsing(string? text, int h, int m, bool valid)
    {
        Assert.Equal(valid, ReconcileOptions.TryParseTimeOfDay(text, out var ts));
        if (valid) Assert.Equal(new TimeSpan(h, m, 0), ts);
    }
}

public class ReconcileSchedulerTests
{
    private readonly FakeReconcileStore _store = new FakeReconcileStore();
    private readonly ListLog _log = new ListLog();
    private readonly FakeClock _clock = new FakeClock { UtcNow = new DateTime(2026, 3, 10, 4, 0, 0, DateTimeKind.Utc) };   // 04:00, local = UTC in these tests

    private ReconcileScheduler Scheduler(bool enabled = true, int max = 5000) =>
        new ReconcileScheduler(_store, _log, _clock, new ReconcileOptions { Enabled = enabled, TimeOfDay = TimeSpan.FromHours(3), MaxEnqueue = max }, utc => utc);

    private static DateTime Utc(int day, int hour, int minute = 0) => new DateTime(2026, 3, day, hour, minute, 0, DateTimeKind.Utc);

    private void Baselined(DateTime? lastRun) =>
        _store.State = new ReconcileState { BaselineAtUtc = Utc(1, 12), LastRunAtUtc = lastRun, TrackedProducts = 100 };

    [Fact]
    public async Task Disabled_never_touches_the_database()
    {
        Baselined(null);
        Assert.False(await Scheduler(enabled: false).TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(0, _store.StateReads);
        Assert.Equal(0, _store.Reconciles);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task Not_due_reads_the_state_but_runs_nothing()
    {
        Baselined(Utc(10, 3, 1));
        Assert.False(await Scheduler().TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _store.StateReads);
        Assert.Equal(0, _store.Reconciles);
    }

    [Fact]
    public async Task Due_runs_with_the_configured_cap_and_asks_for_a_drain_when_rows_were_enqueued()
    {
        Baselined(Utc(9, 3, 1));
        _store.OnReconcile = () => new ReconcileResult { Tracked = 100, Missing = 2, Changed = 1, Enqueued = 3 };

        Assert.True(await Scheduler(max: 1234).TryRunIfDueAsync(CancellationToken.None));

        Assert.Equal(1, _store.Reconciles);
        Assert.Equal(new[] { 1234 }, _store.MaxEnqueues);
        Assert.Contains(_log.Lines, l => l.StartsWith("INFO") && l.Contains("new=2") && l.Contains("changed=1"));
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("WARN") || l.StartsWith("ERROR"));
    }

    [Fact]
    public async Task Due_but_nothing_differs_needs_no_drain()
    {
        Baselined(Utc(9, 3, 1));
        Assert.False(await Scheduler().TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _store.Reconciles);
    }

    [Fact]
    public async Task Leftovers_beyond_the_cap_are_reported()
    {
        Baselined(Utc(9, 3, 1));
        _store.OnReconcile = () => new ReconcileResult { Missing = 7000, Enqueued = 5000, Remaining = 2000 };

        Assert.True(await Scheduler().TryRunIfDueAsync(CancellationToken.None));

        Assert.Contains(_log.Lines, l => l.StartsWith("WARN") && l.Contains("2000 more product(s)") && l.Contains("next run"));
    }

    [Fact]
    public async Task Without_a_baseline_it_refuses_warns_clearly_and_only_once_per_day()
    {
        _store.State = new ReconcileState();   // no baseline
        var s = Scheduler();

        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));

        Assert.Equal(0, _store.Reconciles);
        var warns = _log.Lines.Where(l => l.StartsWith("WARN")).ToList();
        Assert.Single(warns);
        Assert.Contains("NO BASELINE", warns[0]);
        Assert.Contains("reconcile --baseline", warns[0]);

        // next day: warned again (once)
        _clock.UtcNow = Utc(11, 4);
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(2, _log.Lines.Count(l => l.StartsWith("WARN")));
    }

    [Fact]
    public async Task A_baseline_taken_later_is_picked_up_without_a_restart()
    {
        _store.State = new ReconcileState();
        var s = Scheduler();
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));

        _store.State = new ReconcileState { BaselineAtUtc = Utc(10, 4), LastRunAtUtc = Utc(10, 4) };   // baseline counts as today's run
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(0, _store.Reconciles);

        _clock.UtcNow = Utc(11, 3, 2);   // next night
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _store.Reconciles);
    }

    [Fact]
    public async Task Runs_at_most_once_per_day_even_when_asked_on_every_pass()
    {
        Baselined(Utc(9, 3, 1));
        var s = Scheduler();
        _store.OnReconcile = () =>
        {
            Baselined(_clock.UtcNow);   // what VBH_Reconcile stores
            return new ReconcileResult { Enqueued = 1 };
        };

        Assert.True(await s.TryRunIfDueAsync(CancellationToken.None));
        for (var i = 0; i < 10; i++)
        {
            _clock.UtcNow += TimeSpan.FromMinutes(5);
            Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        }
        Assert.Equal(1, _store.Reconciles);

        _clock.UtcNow = Utc(11, 3, 0);
        Assert.True(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(2, _store.Reconciles);
    }

    [Fact]
    public async Task Never_runs_twice_for_the_same_day_even_if_the_database_row_is_not_updated()
    {
        Baselined(Utc(9, 3, 1));
        _store.OnReconcile = () => new ReconcileResult { Enqueued = 1 };   // the fake does NOT store a new LastRunAtUtc
        var s = Scheduler();

        Assert.True(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _store.Reconciles);
    }

    [Fact]
    public async Task Survives_a_restart_because_the_last_run_lives_in_the_database()
    {
        Baselined(Utc(10, 3, 5));   // ran tonight before the service restarted
        Assert.False(await Scheduler().TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(0, _store.Reconciles);
    }

    [Fact]
    public async Task A_failed_run_is_logged_and_retried_only_after_an_hour()
    {
        Baselined(Utc(9, 3, 1));
        _store.ReconcileFailure = new InvalidOperationException("boom");
        var s = Scheduler();

        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Single(_log.Lines, l => l.StartsWith("ERROR") && l.Contains("boom"));
        Assert.Equal(1, _store.Reconciles);
        var reads = _store.StateReads;

        _clock.UtcNow += TimeSpan.FromMinutes(59);
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _store.Reconciles);
        Assert.Equal(reads, _store.StateReads);   // does not even read the state while waiting
        Assert.Single(_log.Lines, l => l.StartsWith("ERROR"));

        _store.ReconcileFailure = null;
        _store.OnReconcile = () => new ReconcileResult { Enqueued = 2 };
        _clock.UtcNow += TimeSpan.FromMinutes(2);
        Assert.True(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(2, _store.Reconciles);
    }

    [Fact]
    public async Task A_state_read_failure_is_also_contained()
    {
        _store.StateFailure = new InvalidOperationException("no such column");
        var s = Scheduler();

        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Contains(_log.Lines, l => l.StartsWith("ERROR") && l.Contains("install.sql"));
        Assert.False(await s.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _store.StateReads);
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        Baselined(Utc(9, 3, 1));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _store.ReconcileFailure = new OperationCanceledException(cts.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Scheduler().TryRunIfDueAsync(cts.Token));
    }

    [Fact]
    public async Task The_schedule_uses_the_converted_local_time()
    {
        // 22:00 UTC is 03:30 the next day at UTC+5:30 (India): due there, not due in UTC
        Baselined(Utc(9, 21));   // 02:30 local on the 10th
        _clock.UtcNow = Utc(9, 22);
        var local = new ReconcileScheduler(_store, _log, _clock, new ReconcileOptions { TimeOfDay = TimeSpan.FromHours(3) }, utc => utc.AddMinutes(330));
        Assert.False(await local.TryRunIfDueAsync(CancellationToken.None));   // runs, enqueues nothing
        Assert.Equal(1, _store.Reconciles);

        _store.Reconciles = 0;
        var utcScheduler = Scheduler();
        Assert.False(await utcScheduler.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(0, _store.Reconciles);   // 22:00 UTC: latest target is 03:00 on the 9th, last run 21:00 on the 9th is after it
    }
}

public class ReconcileInLoopTests
{
    private sealed class Engine : ISyncEngine
    {
        public List<string> Events { get; }
        public Queue<CycleOutcome> Outcomes { get; } = new Queue<CycleOutcome>();
        public Engine(List<string> events) { Events = events; }
        public Task<CycleResult> RunCycleAsync(bool dryRun, CancellationToken ct)
        {
            Events.Add("drain");
            return Task.FromResult(new CycleResult { Outcome = Outcomes.Count > 0 ? Outcomes.Dequeue() : CycleOutcome.Empty });
        }
    }

    private sealed class Wake : IWakeSource
    {
        private readonly List<string> _events;
        private readonly CancellationTokenSource _cts;
        public Wake(List<string> events, CancellationTokenSource cts) { _events = events; _cts = cts; }
        public Task<WakeResult> WaitForWakeAsync(TimeSpan timeout, CancellationToken ct)
        {
            _events.Add("wait");
            _cts.Cancel();   // stop after the first wait
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(WakeResult.TimedOut);
        }
        public Task ResetPendingAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<HealthReport> CheckHealthAsync(CancellationToken ct) => Task.FromResult(new HealthReport { BrokerEnabled = true, QueueExists = true, QueueReceiveEnabled = true });
    }

    private static readonly SyncLoopOptions Opts = new SyncLoopOptions { Debounce = TimeSpan.Zero, DebounceMax = TimeSpan.Zero, SafetyPoll = TimeSpan.FromMinutes(5) };

    private static ReconcileScheduler Scheduler(FakeReconcileStore store, List<string> events, FakeClock clock)
    {
        store.State = new ReconcileState { BaselineAtUtc = clock.UtcNow.AddDays(-5), LastRunAtUtc = clock.UtcNow.AddDays(-2) };
        store.OnReconcile = () =>
        {
            events.Add("reconcile");
            store.State = new ReconcileState { BaselineAtUtc = store.State.BaselineAtUtc, LastRunAtUtc = clock.UtcNow };   // what VBH_Reconcile stores
            return new ReconcileResult { Enqueued = 4 };
        };
        return new ReconcileScheduler(store, new ListLog(), clock, new ReconcileOptions(), utc => utc);
    }

    [Fact]
    public async Task Reconcile_runs_after_a_successful_drain_and_its_rows_are_drained_before_waiting()
    {
        var events = new List<string>();
        using var cts = new CancellationTokenSource();
        var clock = new FakeClock { UtcNow = new DateTime(2026, 3, 10, 4, 0, 0, DateTimeKind.Utc) };
        var store = new FakeReconcileStore();
        var loop = new SyncLoop(new Engine(events), new Wake(events, cts), new ListLog(), clock, new Backoff(), Opts, Scheduler(store, events, clock));

        await loop.RunAsync(cts.Token);

        Assert.Equal(new[] { "drain", "reconcile", "drain", "wait" }, events);
    }

    [Fact]
    public async Task Reconcile_does_not_run_while_the_drain_is_failing()
    {
        var events = new List<string>();
        using var cts = new CancellationTokenSource();
        var clock = new FakeClock { UtcNow = new DateTime(2026, 3, 10, 4, 0, 0, DateTimeKind.Utc), OnDelay = _ => { } };
        var store = new FakeReconcileStore();
        var engine = new Engine(events);
        engine.Outcomes.Enqueue(CycleOutcome.TransientError);
        engine.Outcomes.Enqueue(CycleOutcome.TransientError);
        engine.Outcomes.Enqueue(CycleOutcome.Empty);
        var loop = new SyncLoop(engine, new Wake(events, cts), new ListLog(), clock, new Backoff(), Opts, Scheduler(store, events, clock));

        await loop.RunAsync(cts.Token);

        // two failed drains, then a good one, and only then the reconcile (and its drain)
        Assert.Equal(new[] { "drain", "drain", "drain", "reconcile", "drain", "wait" }, events);
    }

    [Fact]
    public async Task Loop_without_a_scheduler_behaves_as_before()
    {
        var events = new List<string>();
        using var cts = new CancellationTokenSource();
        var loop = new SyncLoop(new Engine(events), new Wake(events, cts), new ListLog(), new FakeClock(), new Backoff(), Opts);
        await loop.RunAsync(cts.Token);
        Assert.Equal(new[] { "drain", "wait" }, events);
    }
}

public class ReconcileArgsTests
{
    private static bool Parse(string[] args, out Vbh.Sync.Service.ReconcileArgs a, out string error) =>
        Vbh.Sync.Service.ReconcileArgs.TryParse(args, out a, out error);

    [Fact]
    public void No_options_is_a_plain_reconcile()
    {
        Assert.True(Parse(new string[0], out var a, out _));
        Assert.False(a.Baseline); Assert.False(a.DryRun); Assert.False(a.Force); Assert.Null(a.Limit);
    }

    [Fact]
    public void Dry_run_limit_and_baseline_options()
    {
        Assert.True(Parse(new[] { "--dry-run", "--limit", "250" }, out var a, out _));
        Assert.True(a.DryRun); Assert.Equal(250, a.Limit);

        Assert.True(Parse(new[] { "--BASELINE", "--dry-run" }, out var b, out _));
        Assert.True(b.Baseline); Assert.True(b.DryRun);

        Assert.True(Parse(new[] { "--baseline", "--force" }, out var c, out _));
        Assert.True(c.Baseline); Assert.True(c.Force);
    }

    [Theory]
    [InlineData("--force")]                       // only with --baseline
    [InlineData("--baseline --limit 5")]
    [InlineData("--limit")]
    [InlineData("--limit 0")]
    [InlineData("--limit -3")]
    [InlineData("--limit abc")]
    [InlineData("--limit 100001")]
    [InlineData("--whatever")]
    public void Bad_options_are_rejected_with_a_message(string line)
    {
        Assert.False(Parse(line.Split(' '), out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }
}
