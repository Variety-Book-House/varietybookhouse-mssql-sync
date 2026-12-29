using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;
using Vbh.Sync.Data;
using Xunit;

namespace Vbh.Sync.Integration.Tests;

/// <summary>Real SqlChangeStore + BrokerListener + SyncEngine against a restored scratch DB and a fake route.</summary>
[Collection("sql")]
public sealed class EndToEndTests : IDisposable
{
    private static long _nextId;
    private readonly ScratchDatabase _db;
    private readonly FakeRoute _route = new FakeRoute();
    private readonly SilentLog _log = new SilentLog();

    public EndToEndTests(ScratchDatabase db)
    {
        _db = db;
        if (TestEnv.SkipReason() != null) return;
        if (_nextId == 0) _nextId = Convert.ToInt64(_db.Scalar("SELECT MAX(Product_ID) FROM dbo.Product_Info")) + 100000;
        _db.Exec("DELETE FROM dbo.VBH_Change_Log; DELETE FROM dbo.VBH_Change_Dead;");
    }

    public void Dispose() => _route.Dispose();

    private sealed class SilentLog : ISyncLog
    {
        public void Info(string message) { }
        public void Warn(string message, Exception? ex = null) { }
        public void Error(string message, Exception? ex = null) { }
    }

    private SyncEngine Engine(string? key = null)
    {
        var api = new HttpSyncApi(_route.BaseUrl, key ?? _route.ExpectedKey, TimeSpan.FromSeconds(10));
        return new SyncEngine(new SqlChangeStore(_db.ConnectionString), api, _log, new SyncEngineOptions { BatchSize = 100, LogReadLimit = 1000, MaxAttempts = 3 });
    }

    private (long Id, string Pub, string Subj, string Auth) Masters()
    {
        var pub = _db.Rows("SELECT TOP 1 Publication_Id, Publication FROM dbo.Publication_Master WHERE LTRIM(RTRIM(Publication)) NOT IN ('', 'NA', 'N/A') ORDER BY Publication_Id")[0];
        var sub = _db.Rows("SELECT TOP 1 Subjaect_Id, Subjaect FROM dbo.Subjaect_Master WHERE LTRIM(RTRIM(Subjaect)) NOT IN ('', 'NA', 'N/A') ORDER BY Subjaect_Id")[0];
        var aut = _db.Rows("SELECT TOP 1 Author_Id, Author FROM dbo.Author_Master WHERE LTRIM(RTRIM(Author)) NOT IN ('', 'NA', 'N/A') ORDER BY Author_Id")[0];
        return (0, ((string)pub[1]).Trim(), ((string)sub[1]).Trim(), ((string)aut[1]).Trim());
    }

    /// <summary>Inserts a product + stock row the way billing would (fires both triggers).</summary>
    private long NewProduct(string barcode, string qty = "7", decimal mrp = 249.50m)
    {
        var id = Interlocked.Increment(ref _nextId);
        _db.Exec($@"
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP, Publication_Id, Subjaect_Id, Author_Id)
SELECT {id}, '  INTEGRATION TEST BOOK {id} ', '{barcode}', {mrp.ToString(System.Globalization.CultureInfo.InvariantCulture)},
       (SELECT TOP 1 Publication_Id FROM dbo.Publication_Master WHERE LTRIM(RTRIM(Publication)) NOT IN ('', 'NA', 'N/A') ORDER BY Publication_Id),
       (SELECT TOP 1 Subjaect_Id FROM dbo.Subjaect_Master WHERE LTRIM(RTRIM(Subjaect)) NOT IN ('', 'NA', 'N/A') ORDER BY Subjaect_Id),
       (SELECT TOP 1 Author_Id FROM dbo.Author_Master WHERE LTRIM(RTRIM(Author)) NOT IN ('', 'NA', 'N/A') ORDER BY Author_Id);
INSERT INTO dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty, Center_ID) VALUES ({id}, {id}, '{qty}', 2);");
        return id;
    }

    private int LogCount() => Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM dbo.VBH_Change_Log"));
    private int DeadCount() => Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM dbo.VBH_Change_Dead"));

    [SqlFact]
    public async Task Insert_produces_created_item_with_joined_names_and_stock()
    {
        var m = Masters();
        var id = NewProduct("ITC" + _nextId, qty: "7");
        Assert.Equal(2, LogCount()); // P/I + S/I
        _route.StatusFor = _ => ("inserted", null);

        var r = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(CycleOutcome.Ok, r.Outcome);
        var item = Assert.Single(_route.Items);
        Assert.Equal(id, item.Value<long>("mssqlProductId"));
        Assert.Equal("created", item.Value<string>("action"));
        Assert.Equal("INTEGRATION TEST BOOK " + id, item.Value<string>("title"));
        Assert.Equal(249.50m, item.Value<decimal>("mrp"));
        Assert.Equal(7, item.Value<int>("stock"));
        Assert.Equal(m.Pub, item.Value<string>("publisher"));
        Assert.Equal(m.Subj, item.Value<string>("subject"));
        Assert.Equal(m.Auth, item.Value<string>("author"));
        Assert.False(item.Value<bool>("barcodeShared"));
        Assert.Equal("Bearer it-key", _route.Requests[0].Auth);
        Assert.Equal("/api/sync/products", _route.Requests[0].PathAndQuery);
        Assert.Equal(0, LogCount());
    }

    [SqlFact]
    public async Task Stock_update_produces_stock_only_updated_item()
    {
        var id = NewProduct("ITU" + _nextId, qty: "7");
        await Engine().RunCycleAsync(false, CancellationToken.None);
        _route.Requests.Clear();

        _db.Exec($"UPDATE dbo.Admin_Stock SET Qty = '3' WHERE Product_ID = {id}");
        Assert.Equal(1, LogCount());
        var r = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(CycleOutcome.Ok, r.Outcome);
        var item = Assert.Single(_route.Items);
        Assert.Equal(new[] { "action", "barcode", "barcodeShared", "mssqlProductId", "stock" }, item.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal("updated", item.Value<string>("action"));
        Assert.Equal(3, item.Value<int>("stock"));
        Assert.Equal(0, LogCount());
    }

    [SqlFact]
    public async Task Doorbell_wakes_the_listener_within_seconds()
    {
        var id = NewProduct("ITW" + _nextId);
        using var listener = new BrokerListener(_db.ConnectionString, _log);
        await listener.WaitForWakeAsync(TimeSpan.Zero, CancellationToken.None); // clear earlier rings, re-arm Pending
        Assert.False(Convert.ToBoolean(_db.Scalar("SELECT Pending FROM dbo.VBH_Sync_State WHERE Id = 1")));

        var sw = Stopwatch.StartNew();
        var wait = listener.WaitForWakeAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        await Task.Delay(500);
        _db.Exec($"UPDATE dbo.Admin_Stock SET Qty = '11' WHERE Product_ID = {id}");
        var result = await wait;
        sw.Stop();

        Assert.Equal(WakeResult.Woke, result);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "woke after " + sw.Elapsed);
        Assert.False(Convert.ToBoolean(_db.Scalar("SELECT Pending FROM dbo.VBH_Sync_State WHERE Id = 1")));
        Assert.Equal(0, Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM dbo.VBH_Sync_Queue")));

        // Nothing pending now: a short wait times out.
        Assert.Equal(WakeResult.TimedOut, await listener.WaitForWakeAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None));
    }

    [SqlFact]
    public async Task Cancelling_a_wait_is_clean_and_the_listener_recovers()
    {
        using var listener = new BrokerListener(_db.ConnectionString, _log);
        await listener.WaitForWakeAsync(TimeSpan.Zero, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listener.WaitForWakeAsync(TimeSpan.FromSeconds(60), cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "cancel took " + sw.Elapsed);
        Assert.Equal(WakeResult.TimedOut, await listener.WaitForWakeAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None));
    }

    [SqlFact]
    public async Task Health_check_re_enables_a_disabled_queue()
    {
        using var listener = new BrokerListener(_db.ConnectionString, _log);
        _db.Exec("ALTER QUEUE dbo.VBH_Sync_Queue WITH STATUS = OFF");
        var h = await listener.CheckHealthAsync(CancellationToken.None);
        Assert.True(h.BrokerEnabled);
        Assert.True(h.QueueReEnabled);
        Assert.True(Convert.ToBoolean(_db.Scalar("SELECT is_receive_enabled FROM sys.service_queues WHERE name = 'VBH_Sync_Queue'")));
        var again = await listener.CheckHealthAsync(CancellationToken.None);
        Assert.True(again.Healthy);
        Assert.Empty(again.Warnings);
    }

    [SqlFact]
    public async Task Invalid_goes_to_dead_letter_table()
    {
        var id = NewProduct("ITI" + _nextId);
        _route.StatusFor = _ => ("invalid", "invalid mrp");

        var r = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(2, r.LogRowsDeadLettered);
        Assert.Equal(0, LogCount());
        var dead = _db.Rows("SELECT Product_ID, Source, Op, Attempts, LastError, LogId FROM dbo.VBH_Change_Dead ORDER BY LogId");
        Assert.Equal(2, dead.Count);
        Assert.All(dead, d =>
        {
            Assert.Equal(id, Convert.ToInt64(d[0]));
            Assert.Equal(1, Convert.ToInt32(d[3]));
            Assert.Equal("invalid: invalid mrp", (string)d[4]);
        });
        Assert.Equal(new[] { "P", "S" }, dead.Select(d => ((string)d[1]).Trim()).OrderBy(s => s));
    }

    [SqlFact]
    public async Task Server_error_leaves_rows_untouched()
    {
        NewProduct("ITE" + _nextId);
        _route.ForceStatus = 500;

        var r = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(CycleOutcome.TransientError, r.Outcome);
        Assert.Equal(2, LogCount());
        Assert.Equal(0, Convert.ToInt32(_db.Scalar("SELECT SUM(Attempts) FROM dbo.VBH_Change_Log")));
        Assert.Equal(0, DeadCount());
    }

    [SqlFact]
    public async Task Wrong_key_is_a_config_error_and_touches_nothing()
    {
        NewProduct("ITK" + _nextId);
        var r = await Engine(key: "wrong").RunCycleAsync(false, CancellationToken.None);
        Assert.Equal(CycleOutcome.ConfigError, r.Outcome);
        Assert.Equal(2, LogCount());
        Assert.Equal(0, Convert.ToInt32(_db.Scalar("SELECT SUM(Attempts) FROM dbo.VBH_Change_Log")));
    }

    [SqlFact]
    public async Task Error_status_counts_attempts_then_dead_letters()
    {
        NewProduct("ITX" + _nextId);
        _route.StatusFor = _ => ("error", "database error 40001");

        await Engine().RunCycleAsync(false, CancellationToken.None);
        Assert.Equal(2, LogCount());
        Assert.Equal(1, Convert.ToInt32(_db.Scalar("SELECT MIN(Attempts) FROM dbo.VBH_Change_Log")));
        await Engine().RunCycleAsync(false, CancellationToken.None);
        await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Equal(0, LogCount());
        Assert.Equal(2, DeadCount());
        Assert.Equal(3, Convert.ToInt32(_db.Scalar("SELECT MIN(Attempts) FROM dbo.VBH_Change_Dead")));
    }

    [SqlFact]
    public async Task Dry_run_changes_nothing()
    {
        NewProduct("ITD" + _nextId);
        _route.StatusFor = _ => ("invalid", "x");

        var r = await Engine().RunCycleAsync(true, CancellationToken.None);

        Assert.True(r.DryRun);
        Assert.Equal("/api/sync/products?dryRun=1", _route.Requests.Single().PathAndQuery);
        Assert.Equal(2, LogCount());
        Assert.Equal(0, DeadCount());
    }

    [SqlFact]
    public async Task Older_product_with_newer_duplicate_barcode_is_flagged_shared()
    {
        var barcode = "ITS" + _nextId;
        var older = NewProduct(barcode);
        var newer = NewProduct(barcode);

        await Engine().RunCycleAsync(false, CancellationToken.None);

        var items = _route.Items.ToDictionary(i => i.Value<long>("mssqlProductId"));
        Assert.True(items[older].Value<bool>("barcodeShared"));
        Assert.False(items[newer].Value<bool>("barcodeShared"));
    }

    [SqlFact]
    public async Task Deleted_product_sends_nothing_and_clears_its_log_rows()
    {
        var id = NewProduct("ITR" + _nextId);
        await Engine().RunCycleAsync(false, CancellationToken.None);
        _route.Requests.Clear();

        _db.Exec($"DELETE FROM dbo.Admin_Stock WHERE Product_ID = {id}; DELETE FROM dbo.Product_Info WHERE Product_ID = {id};");
        Assert.True(LogCount() >= 1);
        var r = await Engine().RunCycleAsync(false, CancellationToken.None);

        Assert.Empty(_route.Requests);
        Assert.Equal(1, r.DeletedProducts);
        Assert.Equal(0, LogCount());
    }

    [SqlFact]
    public async Task Rows_logged_after_the_read_survive_the_cycle()
    {
        var id = NewProduct("ITM" + _nextId);
        // Change stock while the route is answering (i.e. after the engine read the log).
        _route.StatusFor = item =>
        {
            ScratchDatabase.Exec(_db.ConnectionString, $"UPDATE dbo.Admin_Stock SET Qty = '42' WHERE Product_ID = {id}");
            return ("updated", null);
        };

        await Engine().RunCycleAsync(false, CancellationToken.None);

        var left = _db.Rows("SELECT Product_ID, Source, Op FROM dbo.VBH_Change_Log");
        var row = Assert.Single(left);
        Assert.Equal(id, Convert.ToInt64(row[0]));
        Assert.Equal("S", ((string)row[1]).Trim());

        _route.StatusFor = _ => ("updated", null);
        _route.Requests.Clear();
        await Engine().RunCycleAsync(false, CancellationToken.None);
        Assert.Equal(42, _route.Items.Single().Value<int>("stock"));
        Assert.Equal(0, LogCount());
    }

    [SqlFact]
    public async Task Sync_loop_drains_on_doorbell()
    {
        using var listener = new BrokerListener(_db.ConnectionString, _log);
        var engine = Engine();
        var loop = new SyncLoop(engine, listener, _log, SystemClock.Instance, new Backoff(),
            new SyncLoopOptions { Debounce = TimeSpan.FromMilliseconds(300), DebounceMax = TimeSpan.FromSeconds(2), SafetyPoll = TimeSpan.FromMinutes(5) });
        using var cts = new CancellationTokenSource();
        var run = loop.RunAsync(cts.Token);
        await Task.Delay(1500); // startup drain + now waiting on the queue

        var id = NewProduct("ITL" + _nextId);
        var sw = Stopwatch.StartNew();
        while (LogCount() > 0 && sw.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(200);
        cts.Cancel();
        await run;

        Assert.Equal(0, LogCount());
        Assert.Contains(_route.Items, i => i.Value<long>("mssqlProductId") == id);
    }
}
