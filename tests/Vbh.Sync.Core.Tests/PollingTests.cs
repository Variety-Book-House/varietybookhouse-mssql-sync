using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

/// <summary>PollingSyncer: probe gate, diff, every website status against the state, caps, baseline and catchup.</summary>
public class PollingTests
{
    private readonly FakePollingSource _src = new FakePollingSource();
    private readonly FakeStore _products = new FakeStore();   // serves LoadProductsAsync (the read-only product reader)
    private readonly MemoryStateStore _state = new MemoryStateStore();
    private readonly FakeApi _api = new FakeApi();
    private readonly ListLog _log = new ListLog();
    private readonly FakeClock _clock = new FakeClock();

    private PollingSyncer Syncer(int maxPerCycle = 5000, int batch = 100, int readLimit = 1000, int maxAttempts = 3, int fullScanMinutes = 60)
    {
        // A new syncer reads the state afresh, like a service restart.
        return new PollingSyncer(_src, _products, _state, _api, _log, _clock,
            new SyncEngineOptions { BatchSize = batch, LogReadLimit = readLimit, MaxAttempts = maxAttempts },
            new PollingOptions { MaxPerCycle = maxPerCycle, FullScanInterval = TimeSpan.FromMinutes(fullScanMinutes) });
    }

    /// <summary>A billing product: in the product reader and in the hash table.</summary>
    private void Product(long id, int version = 1, string? barcode = null, string qty = "5")
    {
        _products.Product(id, barcode ?? "BC" + id, qty: qty, title: "Title " + id);
        _src.Set(id, version);
    }

    private async Task<PollingSyncer> Baselined(int maxPerCycle = 5000, int maxAttempts = 3)
    {
        var s = Syncer(maxPerCycle, maxAttempts: maxAttempts);
        var r = await s.BaselineAsync(false, false, CancellationToken.None);
        Assert.Equal(PollOutcome.Done, r.Outcome);
        return s;
    }

    private static Task<PollResult> Round(PollingSyncer s, bool force = false, bool dry = false) => s.RunRoundAsync(force, dry, CancellationToken.None);

    private PollingState Reload() => _state.Load().State;

    // ------------------------------------------------------------------ refuse before baseline

    [Fact]
    public async Task Refuses_to_read_or_send_anything_before_a_baseline()
    {
        Product(1);
        var s = Syncer();
        var r = await Round(s);
        Assert.Equal(PollOutcome.NoBaseline, r.Outcome);
        Assert.Contains("baseline", r.Message);
        Assert.Empty(_api.Calls);
        Assert.Equal(0, _src.ProbeCalls);
        Assert.Equal(0, _src.HashCalls);
        Assert.Equal(0, _state.Saves);
    }

    [Fact]
    public async Task Forced_and_dry_rounds_also_refuse_before_a_baseline()
    {
        Product(1);
        var s = Syncer();
        Assert.Equal(PollOutcome.NoBaseline, (await Round(s, force: true)).Outcome);
        Assert.Equal(PollOutcome.NoBaseline, (await Round(s, dry: true)).Outcome);
        Assert.Empty(_api.Calls);
    }

    // ------------------------------------------------------------------ baseline

    [Fact]
    public async Task Baseline_records_every_hash_and_sends_nothing()
    {
        for (var i = 1; i <= 5; i++) Product(i);
        var s = Syncer();
        var r = await s.BaselineAsync(false, false, CancellationToken.None);

        Assert.Equal(PollOutcome.Done, r.Outcome);
        Assert.Equal(5, r.Tracked);
        Assert.Empty(_api.Calls);
        var saved = Reload();
        Assert.True(saved.HasBaseline);
        Assert.Equal(PollingState.KindBaseline, saved.BaselineKind);
        Assert.Equal(5, saved.Settled.Count);
        Assert.Equal(FakePollingSource.H(3, 1), saved.Settled[3]);
        Assert.Equal(_src.Probe, saved.LastProbe);
    }

    [Fact]
    public async Task Baseline_refuses_when_one_exists_unless_forced()
    {
        Product(1);
        var s = await Baselined();
        var saves = _state.Saves;
        var again = await s.BaselineAsync(false, false, CancellationToken.None);
        Assert.Equal(PollOutcome.Refused, again.Outcome);
        Assert.Contains("--force", again.Message);
        Assert.Equal(saves, _state.Saves);

        Product(2);
        var forced = await s.BaselineAsync(false, true, CancellationToken.None);
        Assert.Equal(PollOutcome.Done, forced.Outcome);
        Assert.Equal(2, Reload().Settled.Count);
    }

    [Fact]
    public async Task Baseline_dry_run_writes_nothing()
    {
        Product(1);
        var s = Syncer();
        var r = await s.BaselineAsync(true, false, CancellationToken.None);
        Assert.Equal(PollOutcome.DryRun, r.Outcome);
        Assert.Equal(1, r.Tracked);
        Assert.Equal(0, _state.Saves);
        Assert.Null(_state.Bytes);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task Baseline_refuses_an_empty_database()
    {
        var r = await Syncer().BaselineAsync(false, false, CancellationToken.None);
        Assert.Equal(PollOutcome.Refused, r.Outcome);
        Assert.Null(_state.Bytes);
    }

    // ------------------------------------------------------------------ probe gate

    [Fact]
    public async Task Unchanged_probe_does_no_full_pass()
    {
        Product(1);
        var s = await Baselined();
        var hashCalls = _src.HashCalls;

        var r = await Round(s);

        Assert.Equal(PollOutcome.Unchanged, r.Outcome);
        Assert.False(r.FullScanRan);
        Assert.Equal(hashCalls, _src.HashCalls);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task Changed_probe_runs_the_full_pass_and_sends_the_change()
    {
        Product(1);
        var s = await Baselined();
        _src.Set(1, 2);

        var r = await Round(s);

        Assert.Equal(PollOutcome.Synced, r.Outcome);
        Assert.True(r.FullScanRan);
        Assert.Equal(1, r.Updated);
        var item = Assert.Single(Assert.Single(_api.Calls).Items);
        Assert.Equal(1, item.MssqlProductId);
        Assert.Equal(SyncActions.Updated, item.Action);
        Assert.Equal(FakePollingSource.H(1, 2), Reload().Settled[1]);
    }

    [Fact]
    public async Task Full_pass_runs_when_due_even_if_the_probe_did_not_change()
    {
        Product(1);
        var s = await Baselined();
        // the probe collides: the data changed but the probe number is the same
        _src.Hashes[1] = FakePollingSource.H(1, 99);
        Assert.Equal(PollOutcome.Unchanged, (await Round(s)).Outcome);
        Assert.Empty(_api.Calls);

        _clock.UtcNow += TimeSpan.FromMinutes(61);
        var r = await Round(s);

        Assert.Equal(PollOutcome.Synced, r.Outcome);
        Assert.True(r.FullScanRan);
        Assert.Single(Assert.Single(_api.Calls).Items);
        Assert.Equal(FakePollingSource.H(1, 99), Reload().Settled[1]);
    }

    [Fact]
    public async Task Full_pass_is_not_due_just_before_the_interval()
    {
        Product(1);
        var s = await Baselined();
        _clock.UtcNow += TimeSpan.FromMinutes(59);
        Assert.Equal(PollOutcome.Unchanged, (await Round(s)).Outcome);
    }

    [Fact]
    public async Task A_clock_set_back_forces_a_full_pass()
    {
        Product(1);
        var s = await Baselined();
        _clock.UtcNow -= TimeSpan.FromHours(5);
        Assert.True((await Round(s)).FullScanRan);
    }

    [Fact]
    public async Task Forced_round_ignores_the_probe()
    {
        Product(1);
        var s = await Baselined();
        var r = await Round(s, force: true);
        Assert.True(r.FullScanRan);
        Assert.Equal(PollOutcome.Synced, r.Outcome);
    }

    [Fact]
    public async Task A_clean_round_remembers_the_probe_so_the_next_one_is_skipped()
    {
        Product(1);
        var s = await Baselined();
        _src.Set(1, 2);
        Assert.True((await Round(s)).FullScanRan);
        Assert.Equal(_src.Probe, Reload().LastProbe);
        Assert.Equal(PollOutcome.Unchanged, (await Round(s)).Outcome);
    }

    // ------------------------------------------------------------------ diff

    [Fact]
    public async Task Diff_finds_new_changed_removed_and_unchanged()
    {
        Product(1); Product(2); Product(3); Product(4);
        var s = await Baselined();
        Product(5);                 // new
        _src.Set(2, 2);             // changed
        _src.Remove(3);             // deleted
        _products.Products.Remove(3);

        var dry = await Round(s, dry: true);

        Assert.Equal(PollOutcome.DryRun, dry.Outcome);
        Assert.Equal(4, dry.Tracked);
        Assert.Equal(1, dry.Created);
        Assert.Equal(1, dry.Updated);
        Assert.Equal(2, dry.Unchanged);
        Assert.Equal(1, dry.Removed);
        Assert.Empty(_api.Calls);
        // a dry run writes nothing: the state still has the deleted product
        Assert.True(Reload().Settled.ContainsKey(3));
    }

    [Fact]
    public async Task New_products_are_sent_as_created_with_the_full_payload_and_changed_ones_as_updated_with_stock_only()
    {
        Product(1);
        var s = await Baselined();
        Product(2, qty: "9");
        _src.Set(1, 2);

        var r = await Round(s);

        Assert.Equal(PollOutcome.Synced, r.Outcome);
        var items = Assert.Single(_api.Calls).Items.OrderBy(i => i.MssqlProductId).ToList();
        Assert.Equal(SyncActions.Updated, items[0].Action);
        Assert.Null(items[0].Title);
        Assert.Equal(5, items[0].Stock);
        Assert.Equal(SyncActions.Created, items[1].Action);
        Assert.Equal("Title 2", items[1].Title);
        Assert.Equal("Ruskin Bond", items[1].Author);
        Assert.Equal(9, items[1].Stock);
        Assert.Equal("BC2", items[1].Barcode);
    }

    [Fact]
    public async Task Deleted_products_are_removed_from_the_state_and_never_sent()
    {
        Product(1); Product(2);
        var s = await Baselined();
        _src.Remove(2);
        _products.Products.Remove(2);

        var r = await Round(s);

        Assert.Equal(PollOutcome.Synced, r.Outcome);
        Assert.Equal(1, r.Removed);
        Assert.Empty(_api.Calls);
        Assert.Single(Reload().Settled);
        Assert.False(Reload().Settled.ContainsKey(2));
    }

    [Fact]
    public async Task Products_stay_in_the_state_after_a_round_without_changes()
    {
        Product(1); Product(2);
        var s = await Baselined();
        await Round(s, force: true);
        Assert.Equal(2, Reload().Settled.Count);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task An_empty_read_does_not_wipe_the_tracked_products()
    {
        Product(1); Product(2);
        var s = await Baselined();
        _src.Hashes.Clear();
        _src.Probe++;

        var r = await Round(s);

        Assert.Equal(PollOutcome.Anomaly, r.Outcome);
        Assert.Equal(2, Reload().Settled.Count);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task A_product_deleted_between_the_pass_and_the_load_is_settled_and_not_sent()
    {
        Product(1);
        var s = await Baselined();
        Product(2);
        _products.Products.Remove(2);   // gone from billing after the full pass read it

        var r = await Round(s);

        Assert.Equal(PollOutcome.Synced, r.Outcome);
        Assert.Empty(_api.Calls);
        Assert.True(Reload().Settled.ContainsKey(2));   // the next pass drops it
        Assert.Equal(0, r.Unresolved);
    }

    [Fact]
    public async Task Barcode_shared_with_a_newer_product_is_flagged()
    {
        Product(1, barcode: "DUP");
        var s = await Baselined();
        Product(2, barcode: "DUP");
        _src.Set(1, 2);

        await Round(s);

        var items = _api.Calls.SelectMany(c => c.Items).OrderBy(i => i.MssqlProductId).ToList();
        Assert.True(items[0].BarcodeShared);
        Assert.False(items[1].BarcodeShared);
    }

    // ------------------------------------------------------------------ every contract status against the state

    [Theory]
    [InlineData(SyncStatuses.Updated)]
    [InlineData(SyncStatuses.Inserted)]
    [InlineData(SyncStatuses.SkippedUnmatched)]
    [InlineData(SyncStatuses.SkippedAmbiguous)]
    [InlineData(SyncStatuses.SkippedInsertDisabled)]
    [InlineData(SyncStatuses.SkippedNoChange)]
    public async Task Processed_statuses_record_the_hash_as_settled(string status)
    {
        Product(1);
        var s = await Baselined();
        Product(2);
        _src.Set(1, 2);
        _api.StatusFor = _ => (status, null);

        var r = await Round(s);

        Assert.Equal(PollOutcome.Synced, r.Outcome);
        Assert.Equal(2, r.StatusCounts[status]);
        var st = Reload();
        Assert.Equal(FakePollingSource.H(1, 2), st.Settled[1]);
        Assert.Equal(FakePollingSource.H(2, 1), st.Settled[2]);
        Assert.Empty(st.Dead);
        Assert.Empty(st.Attempts);
        Assert.Equal(_src.Probe, st.LastProbe);
        Assert.Equal(PollOutcome.Unchanged, (await Round(s)).Outcome);
    }

    [Fact]
    public async Task Invalid_is_dead_lettered_and_settled_so_it_is_not_re_sent_until_it_changes()
    {
        Product(1);
        var s = await Baselined();
        _src.Set(1, 2);
        _api.StatusFor = _ => (SyncStatuses.Invalid, "invalid mrp");

        var r = await Round(s);

        Assert.Equal(1, r.DeadLettered);
        var st = Reload();
        var dead = Assert.Single(st.Dead.Values);
        Assert.Equal("invalid: invalid mrp", dead.Reason);
        Assert.Equal(FakePollingSource.H(1, 2), st.Settled[1]);
        // unchanged -> nothing more is sent
        _api.Calls.Clear();
        Assert.Equal(PollOutcome.Unchanged, (await Round(s)).Outcome);
        await Round(s, force: true);
        Assert.Empty(_api.Calls);

        // a change makes it pending again; when the website accepts it the dead letter is cleared
        _src.Set(1, 3);
        _api.StatusFor = _ => (SyncStatuses.Updated, null);
        await Round(s);
        Assert.Single(_api.Calls);
        Assert.Empty(Reload().Dead);
        Assert.Equal(FakePollingSource.H(1, 3), Reload().Settled[1]);
    }

    [Fact]
    public async Task Error_counts_attempts_and_is_dead_lettered_at_max_attempts_without_being_settled()
    {
        Product(1);
        var s = await Baselined(maxAttempts: 3);
        _src.Set(1, 2);
        _api.StatusFor = _ => (SyncStatuses.Error, "db down");

        var r1 = await Round(s);
        Assert.Equal(1, r1.Retried);
        Assert.Equal(1, r1.Unresolved);
        Assert.Equal(1, Reload().Attempts[1]);
        Assert.Null(Reload().LastProbe);                       // not clean: the next round does a full pass
        Assert.Equal(FakePollingSource.H(1, 1), Reload().Settled[1]);   // still the OLD hash

        var r2 = await Round(s);                               // probe unchanged but LastProbe was forgotten
        Assert.True(r2.FullScanRan);
        Assert.Equal(2, Reload().Attempts[1]);

        var r3 = await Round(s);
        Assert.Equal(1, r3.DeadLettered);
        var st = Reload();
        Assert.Empty(st.Attempts);
        var dead = Assert.Single(st.Dead.Values);
        Assert.StartsWith("error after 3 attempts: db down", dead.Reason);
        Assert.Equal(FakePollingSource.H(1, 1), st.Settled[1]);   // not settled: retried after the park time
        Assert.Equal(3, _api.Calls.Count);
    }

    [Fact]
    public async Task A_dead_lettered_product_is_parked_then_retried_after_the_retry_time_or_when_it_changes()
    {
        Product(1);
        var s = await Baselined(maxAttempts: 1);
        _src.Set(1, 2);
        _api.StatusFor = _ => (SyncStatuses.Error, "boom");
        await Round(s);                                       // maxAttempts 1: dead at once
        Assert.Single(Reload().Dead);
        var calls = _api.Calls.Count;

        var parked = await Round(s, force: true);
        Assert.Equal(1, parked.Parked);
        Assert.Equal(calls, _api.Calls.Count);

        _clock.UtcNow += TimeSpan.FromHours(25);
        _api.StatusFor = _ => (SyncStatuses.Updated, null);
        var retried = await Round(s, force: true);
        Assert.Equal(1, retried.Updated);
        Assert.Equal(calls + 1, _api.Calls.Count);
        Assert.Empty(Reload().Dead);
        Assert.Equal(FakePollingSource.H(1, 2), Reload().Settled[1]);
    }

    [Fact]
    public async Task A_change_makes_a_parked_product_pending_at_once()
    {
        Product(1);
        var s = await Baselined(maxAttempts: 1);
        _src.Set(1, 2);
        _api.StatusFor = _ => (SyncStatuses.Error, "boom");
        await Round(s);
        var calls = _api.Calls.Count;

        _src.Set(1, 3);
        _api.StatusFor = _ => (SyncStatuses.Updated, null);
        await Round(s);

        Assert.Equal(calls + 1, _api.Calls.Count);
        Assert.Empty(Reload().Dead);
    }

    [Fact]
    public async Task Missing_result_and_unknown_status_are_handled_like_error()
    {
        Product(1); Product(2);
        var s = await Baselined(maxAttempts: 2);
        _src.Set(1, 2);
        _src.Set(2, 2);
        _api.Responses.Enqueue(new SyncApiResponse
        {
            Outcome = ApiOutcome.Ok,
            Results = new[] { new SyncResultDto { MssqlProductId = 1, Status = "brand_new_status" } },   // product 2 has no result
        });

        var r = await Round(s);

        Assert.Equal(2, r.Retried);
        Assert.Equal(1, r.StatusCounts["unknown_status"]);
        Assert.Equal(1, r.StatusCounts["missing_result"]);
        Assert.Equal(1, Reload().Attempts[1]);
        Assert.Equal(1, Reload().Attempts[2]);
    }

    [Fact]
    public async Task Transient_http_failure_leaves_everything_untouched()
    {
        Product(1);
        var s = await Baselined();
        _src.Set(1, 2);
        var before = _state.Bytes!.ToArray();
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Transient, HttpStatus = 503, Error = "down" });

        var r = await Round(s);

        Assert.Equal(PollOutcome.TransientError, r.Outcome);
        Assert.True(r.NeedsBackoff);
        var st = Reload();
        Assert.Equal(FakePollingSource.H(1, 1), st.Settled[1]);
        Assert.Empty(st.Attempts);
        Assert.Empty(st.Dead);
        Assert.Null(st.LastProbe);
        Assert.NotEqual(before, _state.Bytes);   // only the forgotten probe and the scan time changed

        // the website comes back: the same change is sent and settled
        var r2 = await Round(s);
        Assert.Equal(PollOutcome.Synced, r2.Outcome);
        Assert.Equal(FakePollingSource.H(1, 2), Reload().Settled[1]);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(503)]
    public async Task Config_errors_leave_everything_untouched_and_ask_for_a_backoff(int http)
    {
        Product(1);
        var s = await Baselined();
        _src.Set(1, 2);
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.ConfigError, HttpStatus = http, Error = "nope" });

        var r = await Round(s);

        Assert.Equal(PollOutcome.ConfigError, r.Outcome);
        Assert.True(r.NeedsBackoff);
        Assert.Equal(FakePollingSource.H(1, 1), Reload().Settled[1]);
        Assert.Empty(Reload().Attempts);
    }

    [Fact]
    public async Task Rejected_body_dead_letters_the_chunk_without_settling_it()
    {
        Product(1);
        var s = await Baselined();
        _src.Set(1, 2);
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.BadRequest, HttpStatus = 422, Error = "bad body" });

        var r = await Round(s);

        Assert.Equal(1, r.DeadLettered);
        var st = Reload();
        Assert.StartsWith("request rejected", Assert.Single(st.Dead.Values).Reason);
        Assert.Equal(FakePollingSource.H(1, 1), st.Settled[1]);
    }

    [Fact]
    public async Task A_failure_in_a_later_chunk_keeps_the_earlier_chunks_settled()
    {
        for (var i = 1; i <= 3; i++) Product(i);
        var s = Syncer(batch: 1);
        await s.BaselineAsync(false, false, CancellationToken.None);
        for (var i = 1; i <= 3; i++) _src.Set(i, 2);
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Ok, Results = new[] { new SyncResultDto { MssqlProductId = 1, Status = SyncStatuses.Updated } } });
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Transient, Error = "down" });

        var r = await Round(s);

        Assert.Equal(PollOutcome.TransientError, r.Outcome);
        var st = Reload();
        Assert.Equal(FakePollingSource.H(1, 2), st.Settled[1]);
        Assert.Equal(FakePollingSource.H(2, 1), st.Settled[2]);
        Assert.Equal(FakePollingSource.H(3, 1), st.Settled[3]);
    }

    [Fact]
    public async Task Cancellation_stops_the_round_and_keeps_what_was_settled()
    {
        for (var i = 1; i <= 2; i++) Product(i);
        var s = Syncer(batch: 1);
        await s.BaselineAsync(false, false, CancellationToken.None);
        _src.Set(1, 2);
        _src.Set(2, 2);
        using var cts = new CancellationTokenSource();
        var calls = 0;
        _api.StatusFor = _ =>
        {
            if (++calls == 2) { cts.Cancel(); throw new OperationCanceledException(cts.Token); }   // the request of chunk 2 is cancelled
            return (SyncStatuses.Updated, null);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.RunRoundAsync(false, false, cts.Token));

        Assert.Equal(FakePollingSource.H(1, 2), Reload().Settled[1]);
    }

    // ------------------------------------------------------------------ maxPerCycle

    [Fact]
    public async Task Max_per_cycle_caps_a_round_and_the_rest_follows_on_the_next_rounds()
    {
        Product(1);
        var s = await Baselined(maxPerCycle: 3);
        for (var i = 10; i < 20; i++) Product(i);    // 10 new products

        var r1 = await Round(s);
        Assert.Equal(10, r1.Created);
        Assert.Equal(7, r1.Deferred);
        Assert.Equal(3, r1.ItemsSent);
        Assert.Equal(new long[] { 10, 11, 12 }, _api.Calls.SelectMany(c => c.Items).Select(i => i.MssqlProductId).OrderBy(x => x).ToArray());
        Assert.Null(Reload().LastProbe);      // backlog left: the next round must not be skipped

        var r2 = await Round(s);              // probe did not change, but the backlog forces a pass
        Assert.True(r2.FullScanRan);
        Assert.Equal(3, r2.ItemsSent);
        Assert.Equal(4, r2.Deferred);

        await Round(s); await Round(s);       // 3 + 1
        var last = await Round(s);
        Assert.Equal(PollOutcome.Unchanged, last.Outcome);
        Assert.Equal(11, Reload().Settled.Count);
        Assert.Equal(10, _api.Calls.SelectMany(c => c.Items).Select(i => i.MssqlProductId).Distinct().Count());
    }

    [Fact]
    public async Task Batches_and_read_limit_still_apply_inside_a_round()
    {
        Product(1);
        var s = Syncer(batch: 10, readLimit: 25);
        await s.BaselineAsync(false, false, CancellationToken.None);
        for (var i = 100; i < 160; i++) Product(i);    // 60 new

        var r = await Round(s);

        Assert.Equal(60, r.ItemsSent);
        Assert.All(_api.Calls, c => Assert.True(c.Items.Count <= 10));
        Assert.Equal(61, Reload().Settled.Count);
    }

    // ------------------------------------------------------------------ restart, state file problems

    [Fact]
    public async Task A_restart_continues_from_the_saved_state()
    {
        Product(1);
        await Baselined();
        _src.Set(1, 2);

        var restarted = Syncer();            // a new process reading the same state
        var r = await Round(restarted);

        Assert.Equal(PollOutcome.Synced, r.Outcome);
        Assert.Single(_api.Calls);
    }

    [Fact]
    public async Task A_lost_state_means_no_baseline_and_nothing_is_re_sent()
    {
        Product(1); Product(2);
        await Baselined();
        _state.Bytes = null;                  // the state file was deleted
        _src.Set(1, 2);

        var restarted = Syncer();
        var r = await Round(restarted);

        Assert.Equal(PollOutcome.NoBaseline, r.Outcome);
        Assert.Empty(_api.Calls);
        Assert.Contains(_log.Lines, l => l.StartsWith("WARN") && l.Contains("no state file", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ catchup

    [Fact]
    public async Task Catchup_sends_every_product_as_created_and_records_the_baseline()
    {
        for (var i = 1; i <= 7; i++) Product(i);
        var s = Syncer(batch: 3);

        var r = await s.CatchupAsync(false, false, null, CancellationToken.None);

        Assert.Equal(PollOutcome.Done, r.Outcome);
        Assert.Equal(7, r.ItemsSent);
        var items = _api.Calls.SelectMany(c => c.Items).ToList();
        Assert.All(items, i => Assert.Equal(SyncActions.Created, i.Action));
        Assert.All(items, i => Assert.NotNull(i.Title));
        Assert.Equal(3, _api.Calls.Count);      // 3 + 3 + 1
        var st = Reload();
        Assert.True(st.HasBaseline);
        Assert.Equal(PollingState.KindCatchup, st.BaselineKind);
        Assert.Equal(7, st.Settled.Count);
        Assert.Null(st.CatchupStartedAtUtc);
        // and the loop can send from now on
        _src.Set(2, 2);
        Assert.Equal(PollOutcome.Synced, (await Round(Syncer())).Outcome);
    }

    [Fact]
    public async Task Catchup_dry_run_sends_and_writes_nothing()
    {
        for (var i = 1; i <= 4; i++) Product(i);
        var r = await Syncer().CatchupAsync(true, false, null, CancellationToken.None);
        Assert.Equal(PollOutcome.DryRun, r.Outcome);
        Assert.Equal(4, r.Created);
        Assert.Empty(_api.Calls);
        Assert.Null(_state.Bytes);
        Assert.Equal(0, _state.Saves);
    }

    [Fact]
    public async Task Catchup_with_a_limit_is_partial_and_can_be_resumed_without_re_sending()
    {
        for (var i = 1; i <= 6; i++) Product(i);
        var s = Syncer();

        var first = await s.CatchupAsync(false, false, 4, CancellationToken.None);

        Assert.Equal(PollOutcome.Partial, first.Outcome);
        Assert.Equal(4, first.ItemsSent);
        Assert.Equal(2, first.Deferred);
        var st = Reload();
        Assert.False(st.HasBaseline);
        Assert.NotNull(st.CatchupStartedAtUtc);
        // still no baseline: the loop refuses
        Assert.Equal(PollOutcome.NoBaseline, (await Round(Syncer())).Outcome);

        var second = await Syncer().CatchupAsync(false, false, null, CancellationToken.None);

        Assert.Equal(PollOutcome.Done, second.Outcome);
        Assert.Equal(2, second.ItemsSent);      // only the two that were left
        Assert.Equal(6, _api.Calls.SelectMany(c => c.Items).Select(i => i.MssqlProductId).Distinct().Count());
        Assert.True(Reload().HasBaseline);
    }

    [Fact]
    public async Task Catchup_refuses_when_a_baseline_exists_unless_forced()
    {
        Product(1);
        var s = await Baselined();
        var r = await s.CatchupAsync(false, false, null, CancellationToken.None);
        Assert.Equal(PollOutcome.Refused, r.Outcome);
        Assert.Empty(_api.Calls);

        var forced = await s.CatchupAsync(false, true, null, CancellationToken.None);
        Assert.Equal(PollOutcome.Done, forced.Outcome);
        Assert.Single(_api.Calls);
    }

    [Fact]
    public async Task Catchup_retries_error_answers_and_dead_letters_them_at_max_attempts()
    {
        Product(1); Product(2);
        _api.StatusFor = i => i.MssqlProductId == 2 ? (SyncStatuses.Error, "bad row") : (SyncStatuses.Inserted, null);
        var r = await Syncer(maxAttempts: 3).CatchupAsync(false, false, null, CancellationToken.None);

        Assert.Equal(PollOutcome.Done, r.Outcome);
        var st = Reload();
        Assert.Equal(FakePollingSource.H(1, 1), st.Settled[1]);
        Assert.False(st.Settled.ContainsKey(2));
        Assert.StartsWith("error after 3 attempts", Assert.Single(st.Dead.Values).Reason);
        Assert.Equal(4, _api.Calls.Sum(c => c.Items.Count));   // product 1 once + product 2 three times
    }

    [Fact]
    public async Task Catchup_stops_on_an_http_failure_without_a_baseline()
    {
        for (var i = 1; i <= 3; i++) Product(i);
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Transient, Error = "down" });
        var r = await Syncer().CatchupAsync(false, false, null, CancellationToken.None);
        Assert.Equal(PollOutcome.TransientError, r.Outcome);
        var st = Reload();
        Assert.False(st.HasBaseline);
        Assert.Empty(st.Settled);
    }

    // ------------------------------------------------------------------ loop

    [Fact]
    public async Task Loop_warns_once_per_interval_and_sends_nothing_without_a_baseline()
    {
        Product(1);
        var s = Syncer();
        var cts = new CancellationTokenSource();
        var intervals = 0;
        _clock.OnDelay = _ => { if (++intervals == 3) cts.Cancel(); };
        var loop = new PollingLoop(s, _log, _clock, new Backoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), 0, () => 0.5), new PollingOptions { Interval = TimeSpan.FromSeconds(60) });

        await loop.RunAsync(cts.Token);

        Assert.Empty(_api.Calls);
        Assert.Equal(0, _src.ProbeCalls);
        Assert.Equal(3, _log.Lines.Count(l => l.StartsWith("WARN") && l.Contains("No baseline")));
        Assert.All(_clock.Delays, d => Assert.Equal(TimeSpan.FromSeconds(60), d));
    }

    [Fact]
    public async Task Loop_sends_changes_each_interval_and_skips_quiet_ones()
    {
        Product(1);
        var s = await Baselined();
        var cts = new CancellationTokenSource();
        var n = 0;
        _clock.OnDelay = _ =>
        {
            n++;
            if (n == 1) _src.Set(1, 2);        // a billing edit between two polls
            if (n == 3) cts.Cancel();
        };
        var loop = new PollingLoop(s, _log, _clock, new Backoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), 0, () => 0.5), new PollingOptions { Interval = TimeSpan.FromSeconds(60) });

        await loop.RunAsync(cts.Token);

        Assert.Single(_api.Calls);          // the edit was sent once; the quiet polls were skipped by the probe
        Assert.Equal(1, _src.HashCalls - 1); // baseline pass + exactly one more full pass
    }

    [Fact]
    public async Task Loop_backs_off_after_a_website_failure_and_recovers()
    {
        Product(1);
        var s = await Baselined();
        _src.Set(1, 2);
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Transient, Error = "down" });
        var cts = new CancellationTokenSource();
        var n = 0;
        _clock.OnDelay = _ => { if (++n == 2) cts.Cancel(); };
        var loop = new PollingLoop(s, _log, _clock, new Backoff(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 0, () => 0.5), new PollingOptions { Interval = TimeSpan.FromSeconds(60) });

        await loop.RunAsync(cts.Token);

        Assert.Equal(TimeSpan.FromMinutes(5), _clock.Delays[0]);     // backoff is longer than the interval
        Assert.Equal(TimeSpan.FromSeconds(60), _clock.Delays[1]);    // after the success: back to the interval
        Assert.Equal(FakePollingSource.H(1, 2), Reload().Settled[1]);
    }

    [Fact]
    public async Task Loop_survives_a_sql_failure()
    {
        Product(1);
        var s = await Baselined();
        _src.ProbeFailure = new InvalidOperationException("sql is down");
        var cts = new CancellationTokenSource();
        var n = 0;
        _clock.OnDelay = _ => { if (++n == 1) { _src.ProbeFailure = null; _src.Set(1, 2); } if (n == 3) cts.Cancel(); };
        var loop = new PollingLoop(s, _log, _clock, new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1), 0, () => 0.5), new PollingOptions { Interval = TimeSpan.FromSeconds(60) });

        await loop.RunAsync(cts.Token);

        Assert.Contains(_log.Lines, l => l.StartsWith("ERROR") && l.Contains("Polling round failed"));
        Assert.Single(_api.Calls);
    }

    [Fact]
    public async Task Loop_holds_the_state_lock_and_a_second_writer_is_refused()
    {
        Product(1);
        var s = await Baselined();
        var cts = new CancellationTokenSource();
        var lockedWhileRunning = false;
        _clock.OnDelay = _ => { lockedWhileRunning = _state.Locked; cts.Cancel(); };
        var loop = new PollingLoop(s, _log, _clock, new Backoff(), new PollingOptions { Interval = TimeSpan.FromSeconds(60) });

        await loop.RunAsync(cts.Token);

        Assert.True(lockedWhileRunning);
        Assert.False(_state.Locked);        // released on exit
    }

    [Fact]
    public async Task Loop_reports_a_locked_state_file_and_keeps_trying()
    {
        Product(1);
        var s = await Baselined();
        _state.Locked = true;
        var probesBefore = _src.ProbeCalls;
        var cts = new CancellationTokenSource();
        var n = 0;
        _clock.OnDelay = _ => { if (++n == 2) cts.Cancel(); };
        var loop = new PollingLoop(s, _log, _clock, new Backoff(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1), 0, () => 0.5), new PollingOptions { Interval = TimeSpan.FromSeconds(60) });

        await loop.RunAsync(cts.Token);

        Assert.Equal(2, _log.Lines.Count(l => l.StartsWith("ERROR") && l.Contains("locked")));
        Assert.Equal(probesBefore, _src.ProbeCalls);
    }
}
