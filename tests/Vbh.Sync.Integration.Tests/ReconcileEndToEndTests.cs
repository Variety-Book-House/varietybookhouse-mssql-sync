using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;
using Vbh.Sync.Data;
using Xunit;

namespace Vbh.Sync.Integration.Tests;

/// <summary>
/// The nightly reconcile through the REAL pipeline: SqlChangeStore (hash recording, VBH_Reconcile),
/// the scheduler, SyncEngine and a fake website route, against a restored scratch database.
/// Changes the triggers cannot see are simulated by disabling them around the write.
/// </summary>
[Collection("sql")]
public sealed class ReconcileEndToEndTests : IDisposable
{
    private static long _nextId;
    private readonly ScratchDatabase _db;
    private readonly FakeRoute _route = new FakeRoute();
    private readonly ListLog _log = new ListLog();

    public ReconcileEndToEndTests(ScratchDatabase db)
    {
        _db = db;
        if (TestEnv.SkipReason() != null) return;
        if (_nextId == 0) _nextId = Convert.ToInt64(_db.Scalar("SELECT MAX(Product_ID) FROM dbo.Product_Info")) + 300000;
        _db.Exec("DELETE FROM dbo.VBH_Change_Log; DELETE FROM dbo.VBH_Change_Dead; DELETE FROM dbo.VBH_Sync_Hash; "
               + "UPDATE dbo.VBH_Sync_State SET BaselineAtUtc = NULL, LastReconcileAtUtc = NULL;");
    }

    public void Dispose() => _route.Dispose();

    private sealed class ListLog : ISyncLog
    {
        public System.Collections.Generic.List<string> Lines { get; } = new System.Collections.Generic.List<string>();
        public void Info(string message) { lock (Lines) Lines.Add("INFO " + message); }
        public void Warn(string message, Exception? ex = null) { lock (Lines) Lines.Add("WARN " + message); }
        public void Error(string message, Exception? ex = null) { lock (Lines) Lines.Add("ERROR " + message); }
    }

    private SqlChangeStore Store() => new SqlChangeStore(_db.ConnectionString);

    private SyncEngine Engine() =>
        new SyncEngine(Store(), new HttpSyncApi(_route.BaseUrl, _route.ExpectedKey, TimeSpan.FromSeconds(10)), _log,
            new SyncEngineOptions { BatchSize = 100, LogReadLimit = 1000, MaxAttempts = 3 });

    private int LogCount() => Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM dbo.VBH_Change_Log"));
    private int HashCount() => Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM dbo.VBH_Sync_Hash"));

    /// <summary>Inserts a product + stock row through the triggers (so it is logged like billing does it).</summary>
    private long NewProduct(string barcode, string qty = "7")
    {
        var id = Interlocked.Increment(ref _nextId);
        _db.Exec($@"
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP, Publication_Id, Subjaect_Id, Author_Id)
SELECT {id}, '  RECONCILE IT BOOK {id} ', '{barcode}', 120.00,
       (SELECT TOP 1 Publication_Id FROM dbo.Publication_Master WHERE LTRIM(RTRIM(Publication)) NOT IN ('', 'NA', 'N/A') ORDER BY Publication_Id),
       (SELECT TOP 1 Subjaect_Id FROM dbo.Subjaect_Master WHERE LTRIM(RTRIM(Subjaect)) NOT IN ('', 'NA', 'N/A') ORDER BY Subjaect_Id),
       (SELECT TOP 1 Author_Id FROM dbo.Author_Master WHERE LTRIM(RTRIM(Author)) NOT IN ('', 'NA', 'N/A') ORDER BY Author_Id);
INSERT INTO dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty, Center_ID) VALUES ({id}, {id}, '{qty}', 2);");
        return id;
    }

    /// <summary>Runs SQL with both sync triggers disabled, i.e. the way TRUNCATE / bulk loads / a downtime would bypass them.</summary>
    private void Blind(string sql)
    {
        _db.Exec("DISABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info; DISABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;");
        try { _db.Exec(sql); }
        finally { _db.Exec("ENABLE TRIGGER dbo.trg_VBH_Product_Info_Sync ON dbo.Product_Info; ENABLE TRIGGER dbo.trg_VBH_Admin_Stock_Sync ON dbo.Admin_Stock;"); }
    }

    [SqlFact]
    public async Task A_synced_product_gets_its_current_hash_recorded_after_the_website_answered()
    {
        var id = NewProduct("RIT" + _nextId);
        Assert.Equal(0, HashCount());

        var r = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(CycleOutcome.Ok, r.Outcome);
        Assert.Equal(1, HashCount());   // one product, although it had a product and a stock log row
        Assert.True(Convert.ToBoolean(_db.Scalar(
            $"SELECT CASE WHEN h.Hash = v.Hash THEN 1 ELSE 0 END FROM dbo.VBH_Sync_Hash h JOIN dbo.VBH_Product_Hash v ON v.Product_ID = h.Product_ID WHERE h.Product_ID = {id}")));
    }

    [SqlFact]
    public async Task Nothing_is_recorded_when_the_website_is_down()
    {
        NewProduct("RID" + _nextId);
        _route.ForceStatus = 503;

        var r = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(CycleOutcome.ConfigError, r.Outcome);
        Assert.Equal(0, HashCount());
        Assert.Equal(2, LogCount());
    }

    [SqlFact]
    public async Task Changes_the_triggers_missed_flow_through_the_normal_pipeline_and_converge()
    {
        var store = Store();
        var changed = NewProduct("RIC" + _nextId, qty: "7");
        await Engine().RunCycleAsync(false, CancellationToken.None);   // settles it and records its hash
        _route.Requests.Clear();

        // nothing recorded as synced before the baseline: the reconcile refuses
        await Assert.ThrowsAsync<System.Data.SqlClient.SqlException>(() => store.ReconcileAsync(5000, false, CancellationToken.None));
        Assert.Equal(0, LogCount());

        var baseline = await store.BaselineAsync(false, false, CancellationToken.None);
        Assert.True(baseline.Tracked > 100000);
        Assert.Equal(0, baseline.Enqueued);
        Assert.Equal(0, LogCount());                       // the baseline flooded nothing
        Assert.Equal(baseline.Tracked, HashCount());
        var clean = await store.ReconcileAsync(5000, false, CancellationToken.None);
        Assert.Equal(0, clean.Enqueued + clean.Missing + clean.Changed);

        // blind spots: a stock change and a brand new product, neither logged by the triggers
        var fresh = Interlocked.Increment(ref _nextId);
        Blind($@"UPDATE dbo.Admin_Stock SET Qty = '3' WHERE Product_ID = {changed};
                 INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES ({fresh}, ' BULK LOADED {fresh} ', 'RIB{fresh}', 55.5);
                 INSERT INTO dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty, Center_ID) VALUES ({fresh}, {fresh}, '12', 2);");
        Assert.Equal(0, LogCount());

        var dry = await store.ReconcileAsync(5000, true, CancellationToken.None);
        Assert.Equal((1, 1, 2), (dry.Missing, dry.Changed, dry.Enqueued));
        Assert.Equal(0, LogCount());

        var run = await store.ReconcileAsync(5000, false, CancellationToken.None);
        Assert.Equal((1, 1, 2, 0), (run.Missing, run.Changed, run.Enqueued, run.Remaining));
        Assert.Equal(2, LogCount());

        // the NORMAL drain sends them
        _route.StatusFor = item => item.Value<string>("action") == "created" ? ("inserted", null) : ("updated", null);
        var cycle = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(CycleOutcome.Ok, cycle.Outcome);
        var items = _route.Items.ToDictionary(i => i.Value<long>("mssqlProductId"));
        Assert.Equal(2, items.Count);
        Assert.Equal("updated", items[changed].Value<string>("action"));
        Assert.Equal(3, items[changed].Value<int>("stock"));
        Assert.Equal("created", items[fresh].Value<string>("action"));
        Assert.Equal("BULK LOADED " + fresh, items[fresh].Value<string>("title"));
        Assert.Equal(12, items[fresh].Value<int>("stock"));
        Assert.Equal(0, LogCount());

        // converged: the drain recorded both, so the next reconcile finds nothing
        var again = await store.ReconcileAsync(5000, false, CancellationToken.None);
        Assert.Equal(0, again.Missing + again.Changed + again.Enqueued + again.SkippedPending);
    }

    [SqlFact]
    public async Task The_scheduler_drives_the_real_store_only_after_a_baseline_and_only_when_due()
    {
        var store = Store();
        var clock = new FixedClock();
        var scheduler = new ReconcileScheduler(store, _log, clock, new ReconcileOptions { TimeOfDay = TimeSpan.FromHours(3), MaxEnqueue = 5000 }, utc => utc);
        var id = NewProduct("RIS" + _nextId);
        await Engine().RunCycleAsync(false, CancellationToken.None);

        // no baseline: refuses and says so
        Assert.False(await scheduler.TryRunIfDueAsync(CancellationToken.None));
        Assert.Contains(_log.Lines, l => l.StartsWith("WARN") && l.Contains("NO BASELINE"));
        Assert.Equal(0, LogCount());

        await store.BaselineAsync(false, false, CancellationToken.None);
        var state = await store.GetStateAsync(CancellationToken.None);
        Assert.NotNull(state.BaselineAtUtc);
        Assert.NotNull(state.LastRunAtUtc);
        Assert.Equal(state.TrackedProducts, HashCount());

        // right after the baseline it already counts as today's run
        clock.UtcNow = DateTime.UtcNow.AddMinutes(1);
        Assert.False(await scheduler.TryRunIfDueAsync(CancellationToken.None));

        // blind change, and the last run was two nights ago: due now, enqueues, asks for a drain
        Blind($"UPDATE dbo.Product_Info SET Pro_MRP = 99.99 WHERE Product_ID = {id}");
        _db.Exec("UPDATE dbo.VBH_Sync_State SET LastReconcileAtUtc = DATEADD(DAY, -2, GETUTCDATE()) WHERE Id = 1");
        var fresh = new ReconcileScheduler(store, _log, clock, new ReconcileOptions { TimeOfDay = TimeSpan.FromHours(3), MaxEnqueue = 5000 }, utc => utc);
        Assert.True(await fresh.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, LogCount());
        Assert.Equal(1, Convert.ToInt32(_db.Scalar($"SELECT COUNT(*) FROM dbo.VBH_Change_Log WHERE Product_ID = {id} AND Source = 'P' AND Op = 'U'")));

        // and not again the same day
        Assert.False(await fresh.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, LogCount());
    }

    [SqlFact]
    public async Task A_second_baseline_needs_force()
    {
        var store = Store();
        await store.BaselineAsync(false, false, CancellationToken.None);
        var ex = await Assert.ThrowsAsync<System.Data.SqlClient.SqlException>(() => store.BaselineAsync(false, false, CancellationToken.None));
        Assert.Contains("baseline already exists", ex.Message);
        var dry = await store.BaselineAsync(true, false, CancellationToken.None);
        Assert.True(dry.DryRun);
        await store.BaselineAsync(false, true, CancellationToken.None);
    }

    [SqlFact]
    public async Task The_sync_keeps_working_on_an_install_without_the_hash_table()
    {
        var id = NewProduct("RIO" + _nextId);
        _db.Exec("EXEC sp_rename N'dbo.VBH_Sync_Hash', N'VBH_Sync_Hash_off'");
        try
        {
            var r = await Engine().RunCycleAsync(false, CancellationToken.None);   // the engine swallows the bookkeeping failure
            Assert.Equal(CycleOutcome.Ok, r.Outcome);
            Assert.Equal(0, LogCount());
            Assert.Equal(1, _route.Items.Count(i => i.Value<long>("mssqlProductId") == id));
            Assert.Contains(_log.Lines, l => l.StartsWith("WARN") && l.Contains("nightly reconcile"));
        }
        finally
        {
            _db.Exec("EXEC sp_rename N'dbo.VBH_Sync_Hash_off', N'VBH_Sync_Hash'");
        }
    }

    private sealed class FixedClock : IClock
    {
        public DateTime UtcNow { get; set; } = DateTime.UtcNow;
        public Task Delay(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;
    }
}
