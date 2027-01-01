using System;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Threading;
using Vbh.Sync.Core;
using Vbh.Sync.Data;

namespace Vbh.Sync.Service;

/// <summary>The command line side of polling mode: check, --once, --dry-run, baseline, catchup. The logic lives in Core (PollingSyncer).</summary>
internal static class PollingCommands
{
    /// <summary>`check` in polling mode: SELECT-only probes of the database, the state file and the website.</summary>
    public static int Check(SyncConfig cfg, Action<string> pass, Action<string> fail, Action<string> warn, Func<int> failures)
    {
        var ct = CancellationToken.None;
        pass("mode polling: the billing database is only read (nothing is installed in it)");

        var sqlOk = false;
        var source = new SqlPollingSource(cfg.Sql.ConnectionString);
        try
        {
            var info = source.ReadInfoAsync(ct).GetAwaiter().GetResult();
            pass("SQL connection to " + info.Server + " / " + info.Database + " (Product_Info " + info.ProductInfoRows + ", Admin_Stock " + info.AdminStockRows
                + ", publishers " + info.PublicationRows + ", subjects " + info.SubjectRows + ", authors " + info.AuthorRows + " rows)");
            sqlOk = true;
            if (info.WritePermissions == 0) pass("the SQL login has no write permission on Product_Info / Admin_Stock (read-only)");
            else warn("the SQL login CAN write to Product_Info / Admin_Stock. The service never does, but use a SELECT-only login: sql/create-readonly-login.sql");
        }
        catch (SqlException ex)
        {
            fail("SQL: error " + ex.Number + ": " + ex.Message + " (the login needs SELECT on Product_Info, Admin_Stock, Publication_Master, Subjaect_Master, Author_Master)");
        }
        catch (Exception ex)
        {
            fail("SQL: " + ex.GetType().Name + ": " + ex.Message);
        }

        if (sqlOk)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var probe = source.ReadProbeAsync(ct).GetAwaiter().GetResult();
                var probeMs = sw.ElapsedMilliseconds;
                sw.Restart();
                var hashes = source.ReadHashesAsync(ct).GetAwaiter().GetResult();
                pass("change probe " + probe + " in " + probeMs + " ms; full pass: " + hashes.Count + " products with a barcode in " + sw.ElapsedMilliseconds + " ms");
            }
            catch (Exception ex)
            {
                fail("polling queries: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        var store = new FilePollingStateStore(cfg.ResolveStateFile());
        var load = store.Load();
        switch (load.Status)
        {
            case StateLoadStatus.Loaded:
                var st = load.State;
                if (st.HasBaseline)
                    pass("state file " + store.Location + ": " + st.Settled.Count + " products, baseline " + st.BaselineAtUtc!.Value.ToString("yyyy-MM-dd HH:mm") + " UTC (" + st.BaselineKind
                        + "), last full pass " + (st.LastFullScanAtUtc.HasValue ? st.LastFullScanAtUtc.Value.ToString("yyyy-MM-dd HH:mm") + " UTC" : "never") + ", dead letters " + st.Dead.Count);
                else
                    warn("state file " + store.Location + " has no baseline" + (st.CatchupStartedAtUtc.HasValue ? " (a catchup is unfinished)" : "") + ": nothing is sent until you run 'VbhSync.exe baseline' or 'VbhSync.exe catchup'");
                break;
            case StateLoadStatus.Missing:
                warn("no state file at " + store.Location + ": nothing is sent until you run 'VbhSync.exe baseline' (website already filled) or 'VbhSync.exe catchup' (send everything once)");
                break;
            case StateLoadStatus.RestoredFromBackup:
                warn(load.Message!);
                break;
            default:
                fail(load.Message!);
                break;
        }

        CheckCommand.WebsiteProbe(cfg, ct, pass, fail);

        var n = failures();
        Console.WriteLine(n == 0 ? "All checks passed." : n + " check(s) failed.");
        return n == 0 ? 0 : 1;
    }

    /// <summary>`--once`: full passes until nothing is left (each is capped by polling.maxPerCycle). Refuses before a baseline.</summary>
    public static int RunOnce(string configPath)
    {
        using (var host = SyncHost.Create(configPath, console: true))
        {
            try
            {
                using (host.Poller.AcquireLock())
                {
                    PollResult r;
                    do
                    {
                        r = host.Poller.RunRoundAsync(forceFull: true, dryRun: false, CancellationToken.None).GetAwaiter().GetResult();
                        Console.WriteLine(r.ToString());
                    }
                    while (r.Outcome == PollOutcome.Synced && r.Deferred > 0);
                    return Exit(r);
                }
            }
            catch (StateLockedException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }

    /// <summary>`--dry-run`: read-only plan. Prints counts; sends nothing, writes nothing (no state, no lock).</summary>
    public static int DryRun(string configPath)
    {
        using (var host = SyncHost.Create(configPath, console: true))
        {
            var r = host.Poller.RunRoundAsync(forceFull: true, dryRun: true, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(r.ToString());
            if (r.Outcome == PollOutcome.NoBaseline) Console.WriteLine(r.Message);
            Console.WriteLine("Dry run: nothing was sent, and nothing was written to the database, the state file or the website.");
            return Exit(r);
        }
    }

    public static int Baseline(string configPath, PollingArgs a)
    {
        using (var host = SyncHost.Create(configPath, console: true))
        {
            try
            {
                using (a.DryRun ? null : host.Poller.AcquireLock())
                {
                    var r = host.Poller.BaselineAsync(a.DryRun, a.Force, CancellationToken.None).GetAwaiter().GetResult();
                    Console.WriteLine(r.ToString());
                    if (r.Outcome == PollOutcome.Done)
                        Console.WriteLine("Baseline recorded. From now on the service sends only products that are new or changed since this moment.");
                    if (a.DryRun) Console.WriteLine("Dry run: nothing was written.");
                    return Exit(r);
                }
            }
            catch (StateLockedException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }

    public static int Catchup(string configPath, PollingArgs a)
    {
        using (var host = SyncHost.Create(configPath, console: true))
        {
            try
            {
                using (a.DryRun ? null : host.Poller.AcquireLock())
                {
                    var r = host.Poller.CatchupAsync(a.DryRun, a.Force, a.Limit, CancellationToken.None).GetAwaiter().GetResult();
                    Console.WriteLine(r.ToString());
                    if (a.DryRun) Console.WriteLine("Dry run: nothing was sent and nothing was written.");
                    return Exit(r);
                }
            }
            catch (StateLockedException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }

    private static int Exit(PollResult r)
    {
        switch (r.Outcome)
        {
            case PollOutcome.Synced:
            case PollOutcome.Unchanged:
            case PollOutcome.DryRun:
            case PollOutcome.Done:
                return 0;
            default:
                if (!string.IsNullOrEmpty(r.Message)) Console.Error.WriteLine(r.Outcome + ": " + r.Message);
                return 1;
        }
    }
}
