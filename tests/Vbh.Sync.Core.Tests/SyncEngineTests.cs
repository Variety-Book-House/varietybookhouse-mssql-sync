using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class SyncEngineTests
{
    private readonly FakeStore _store = new FakeStore();
    private readonly FakeApi _api = new FakeApi();
    private readonly ListLog _log = new ListLog();

    private SyncEngine Engine(int batch = 100, int readLimit = 1000, int maxAttempts = 3) =>
        new SyncEngine(_store, _api, _log, new SyncEngineOptions { BatchSize = batch, LogReadLimit = readLimit, MaxAttempts = maxAttempts });

    private Task<CycleResult> Run(bool dryRun = false, SyncEngine? engine = null) => (engine ?? Engine()).RunCycleAsync(dryRun, CancellationToken.None);

    [Fact]
    public async Task Empty_log_does_nothing()
    {
        var r = await Run();
        Assert.Equal(CycleOutcome.Empty, r.Outcome);
        Assert.Empty(_api.Calls);
    }

    [Theory]
    [InlineData(SyncStatuses.Updated)]
    [InlineData(SyncStatuses.Inserted)]
    [InlineData(SyncStatuses.SkippedUnmatched)]
    [InlineData(SyncStatuses.SkippedAmbiguous)]
    [InlineData(SyncStatuses.SkippedInsertDisabled)]
    [InlineData(SyncStatuses.SkippedNoChange)]
    public async Task Processed_statuses_delete_log_rows(string status)
    {
        _store.Product(1, "A");
        _store.Add(1, 'P', 'I');
        _store.Add(1, 'S', 'I');
        _api.StatusFor = _ => (status, null);

        var r = await Run();

        Assert.Equal(CycleOutcome.Ok, r.Outcome);
        Assert.Empty(_store.Log);
        Assert.Empty(_store.Dead);
        Assert.Equal(1, r.StatusCounts[status]);
        Assert.Equal(2, r.LogRowsDeleted);
        Assert.Single(_api.Calls);
        Assert.False(_api.Calls[0].DryRun);
    }

    [Fact]
    public async Task Invalid_goes_to_dead_letter_with_reason()
    {
        _store.Product(1, "A");
        _store.Product(2, "B");
        _store.Add(1, 'S', 'U');
        _store.Add(2, 'S', 'U');
        _api.StatusFor = i => i.MssqlProductId == 1 ? (SyncStatuses.Invalid, "invalid mrp") : (SyncStatuses.Updated, null);

        var r = await Run();

        var dead = Assert.Single(_store.Dead);
        Assert.Equal(1, dead.Entry.ProductId);
        Assert.Equal("invalid: invalid mrp", dead.Reason);
        Assert.Empty(_store.Log);
        Assert.Equal(1, r.LogRowsDeadLettered);
    }

    [Fact]
    public async Task Invalid_result_with_null_id_is_matched_by_position()
    {
        _store.Product(1, "A");
        _store.Add(1, 'S', 'U');
        _api.Responses.Enqueue(new SyncApiResponse
        {
            Outcome = ApiOutcome.Ok,
            Results = new[] { new SyncResultDto { MssqlProductId = null, Status = SyncStatuses.Invalid, Reason = "item must be an object" } },
        });
        await Run();
        Assert.Single(_store.Dead);
    }

    [Fact]
    public async Task Error_increments_attempts_then_dead_letters_at_three()
    {
        _store.Product(1, "A");
        _store.Add(1, 'S', 'U');
        _api.StatusFor = _ => (SyncStatuses.Error, "database error 40001");

        var r1 = await Run();
        Assert.Equal(1, _store.Log.Single().Attempts);
        Assert.Equal(1, r1.LogRowsRetried);
        Assert.Empty(_store.Dead);

        await Run();
        Assert.Equal(2, _store.Log.Single().Attempts);

        var r3 = await Run();
        Assert.Empty(_store.Log);
        var dead = Assert.Single(_store.Dead);
        Assert.Equal(3, dead.Attempts);
        Assert.Contains("error after 3 attempts: database error 40001", dead.Reason);
        Assert.Equal(1, r3.LogRowsDeadLettered);
    }

    [Fact]
    public async Task Error_recovers_when_a_later_attempt_succeeds()
    {
        _store.Product(1, "A");
        _store.Add(1, 'S', 'U');
        _api.StatusFor = _ => (SyncStatuses.Error, null);
        await Run();
        _api.StatusFor = _ => (SyncStatuses.Updated, null);
        await Run();
        Assert.Empty(_store.Log);
        Assert.Empty(_store.Dead);
    }

    [Fact]
    public async Task Missing_result_counts_as_an_attempt()
    {
        _store.Product(1, "A");
        _store.Add(1, 'S', 'U');
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Ok, Results = new[] { new SyncResultDto { MssqlProductId = 999, Status = SyncStatuses.Updated } } });
        var r = await Run();
        Assert.Equal(1, _store.Log.Single().Attempts);
        Assert.Equal(1, r.StatusCounts["missing_result"]);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task Config_errors_stop_the_cycle_and_touch_nothing(int status)
    {
        for (var i = 1; i <= 3; i++) { _store.Product(i, "B" + i); _store.Add(i, 'S', 'U'); }
        _api.Responses.Enqueue(HttpSyncApi.Interpret(status, "{\"error\":\"Unauthorized\"}", 1));

        var r = await Run(engine: Engine(batch: 1));

        Assert.Equal(CycleOutcome.ConfigError, r.Outcome);
        Assert.Single(_api.Calls); // stopped after the first chunk
        Assert.Equal(3, _store.Log.Count);
        Assert.All(_store.Log, e => Assert.Equal(0, e.Attempts));
        Assert.Equal(0, _store.Writes);
        Assert.False(r.AnyMore);
        Assert.Equal(3, r.LogRowsLeft);
        Assert.Contains(_log.Lines, l => l.StartsWith("ERROR") && l.Contains("api.apiKey"));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(504)]
    [InlineData(429)]
    public async Task Server_errors_leave_rows_untouched(int status)
    {
        _store.Product(1, "A");
        _store.Add(1, 'S', 'U');
        _api.Responses.Enqueue(HttpSyncApi.Interpret(status, "{\"error\":\"sync failed\"}", 1));

        var r = await Run();

        Assert.Equal(CycleOutcome.TransientError, r.Outcome);
        Assert.Equal(0, _store.Log.Single().Attempts);
        Assert.Equal(0, _store.Writes);
    }

    [Fact]
    public async Task Timeout_or_network_error_leaves_rows_untouched()
    {
        _store.Product(1, "A");
        _store.Add(1, 'S', 'U');
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Transient, Error = "request timed out" });
        var r = await Run();
        Assert.Equal(CycleOutcome.TransientError, r.Outcome);
        Assert.Single(_store.Log);
        Assert.Equal(0, _store.Writes);
    }

    [Fact]
    public async Task Earlier_chunks_are_settled_when_a_later_chunk_fails()
    {
        for (var i = 1; i <= 3; i++) { _store.Product(i, "B" + i); _store.Add(i, 'S', 'U'); }
        _api.Responses.Enqueue(new SyncApiResponse { Outcome = ApiOutcome.Ok, Results = new[] { new SyncResultDto { MssqlProductId = 1, Status = SyncStatuses.Updated } } });
        _api.Responses.Enqueue(HttpSyncApi.Interpret(500, "", 1));

        var r = await Run(engine: Engine(batch: 1));

        Assert.Equal(CycleOutcome.TransientError, r.Outcome);
        Assert.Equal(new long[] { 2, 3 }, _store.Log.Select(e => e.ProductId));
        Assert.Equal(2, r.LogRowsLeft);
    }

    [Fact]
    public async Task Bad_request_dead_letters_only_that_chunk()
    {
        for (var i = 1; i <= 3; i++) { _store.Product(i, "B" + i); _store.Add(i, 'S', 'U'); }
        _api.Responses.Enqueue(HttpSyncApi.Interpret(400, "{\"error\":\"body must be { items: [...] }\"}", 2));

        var r = await Run(engine: Engine(batch: 2));

        Assert.Equal(CycleOutcome.Ok, r.Outcome);
        Assert.Equal(2, _store.Dead.Count);
        Assert.All(_store.Dead, d => Assert.StartsWith("request rejected", d.Reason));
        Assert.Empty(_store.Log); // chunk 2 succeeded with the default status
        Assert.Equal(2, _api.Calls.Count);
    }

    [Fact]
    public async Task Rows_arriving_mid_cycle_survive()
    {
        _store.Product(1, "A");
        _store.Add(1, 'S', 'U');
        _store.AfterRead = () => { _store.AfterRead = null; _store.Add(1, 'S', 'U'); _store.Add(2, 'P', 'I'); };

        await Run();

        Assert.Equal(new long[] { 2, 3 }, _store.Log.Select(e => e.LogId));
    }

    [Fact]
    public async Task Deleted_and_no_barcode_products_are_dropped_without_sending()
    {
        _store.Product(2, "0");
        _store.Add(1, 'P', 'D'); // no row: deleted
        _store.Add(2, 'S', 'U'); // barcode "0"

        var r = await Run();

        Assert.Empty(_api.Calls);
        Assert.Empty(_store.Log);
        Assert.Equal(1, r.DeletedProducts);
        Assert.Equal(1, r.NoBarcodeProducts);
        Assert.Equal(2, r.LogRowsDeleted);
    }

    [Fact]
    public async Task Dry_run_changes_nothing()
    {
        _store.Product(1, "A");
        _store.Product(2, "B");
        _store.Product(3, "0");
        _store.Add(1, 'S', 'U');
        _store.Add(2, 'S', 'U', attempts: 2);
        _store.Add(3, 'S', 'U');
        _store.Add(4, 'P', 'D');
        _api.StatusFor = i => i.MssqlProductId == 1 ? (SyncStatuses.Invalid, "x") : (SyncStatuses.Error, "y");

        var r = await Run(dryRun: true);

        Assert.True(_api.Calls.Single().DryRun);
        Assert.Equal(0, _store.Writes);
        Assert.Equal(4, _store.Log.Count);
        Assert.Empty(_store.Dead);
        Assert.Equal(2, _store.Log.Single(e => e.ProductId == 2).Attempts);
        Assert.Equal(1, r.StatusCounts[SyncStatuses.Invalid]);
        Assert.Equal(1, r.StatusCounts[SyncStatuses.Error]);
        Assert.True(r.DryRun);
        Assert.Contains("[dry run]", r.ToString());
    }

    [Fact]
    public async Task Chunks_respect_batch_size_and_any_more_is_reported()
    {
        for (var i = 1; i <= 250; i++) { _store.Product(i, "C" + i); _store.Add(i, 'S', 'U'); }

        var r = await Run(engine: Engine(batch: 100, readLimit: 250));

        Assert.Equal(new[] { 100, 100, 50 }, _api.Calls.Select(c => c.Items.Count));
        Assert.True(r.AnyMore); // read hit the limit
        Assert.Empty(_store.Log);
        var r2 = await Run(engine: Engine(batch: 100, readLimit: 250));
        Assert.Equal(CycleOutcome.Empty, r2.Outcome);
    }

    [Fact]
    public async Task Read_limit_leaves_the_rest_for_the_next_cycle()
    {
        for (var i = 1; i <= 5; i++) { _store.Product(i, "C" + i); _store.Add(i, 'S', 'U'); }
        var r = await Run(engine: Engine(readLimit: 3));
        Assert.True(r.AnyMore);
        Assert.Equal(new long[] { 4, 5 }, _store.Log.Select(e => e.ProductId));
    }

    [Fact]
    public async Task Shared_barcode_uses_max_product_id_from_store()
    {
        _store.Product(5, "DUP");
        _store.Product(8, "dup "); // newer product, different case/spacing
        _store.Add(5, 'S', 'U');
        await Run();
        Assert.True(_api.Calls.Single().Items.Single().BarcodeShared);
    }
}
