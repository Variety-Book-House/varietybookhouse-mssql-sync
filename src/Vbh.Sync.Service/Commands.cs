using System;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using System.Threading;
using Vbh.Sync.Core;
using Vbh.Sync.Data;

namespace Vbh.Sync.Service;

/// <summary>`check`: PASS/FAIL lines for config, SQL, Broker and the website route.</summary>
internal static class CheckCommand
{
    public const string PingBarcode = "__vbh_ping__";

    public static int Run(string configPath)
    {
        var failures = 0;
        void Pass(string what) => Console.WriteLine("PASS  " + what);
        void Fail(string what) { failures++; Console.WriteLine("FAIL  " + what); }
        void Warn(string what) => Console.WriteLine("WARN  " + what);

        LoadedConfig loaded;
        try
        {
            loaded = SyncConfigLoader.LoadFile(configPath, new DpapiSecretProtector());
            Pass("config " + configPath);
            foreach (var w in loaded.Warnings) Warn(w);
        }
        catch (ConfigException ex)
        {
            Fail("config: " + ex.Message);
            return 1;
        }
        var cfg = loaded.Config;
        var ct = CancellationToken.None;

        var sqlOk = false;
        try
        {
            var store = new SqlChangeStore(cfg.Sql.ConnectionString, 30);
            using (var conn = store.OpenAsync(ct).GetAwaiter().GetResult())
            using (var cmd = new SqlCommand("SELECT @@SERVERNAME, DB_NAME(), (SELECT COUNT(*) FROM dbo.VBH_Change_Log), (SELECT COUNT(*) FROM dbo.VBH_Change_Dead)", conn))
            using (var r = cmd.ExecuteReader())
            {
                r.Read();
                Pass("SQL connection to " + r.GetValue(0) + " / " + r.GetValue(1) + " (change log rows: " + r.GetValue(2) + ", dead letters: " + r.GetValue(3) + ")");
                sqlOk = true;
            }
            var entries = store.ReadLogAsync(1, ct).GetAwaiter().GetResult();
            Pass("can read dbo.VBH_Change_Log");
        }
        catch (SqlException ex)
        {
            Fail("SQL: error " + ex.Number + ": " + ex.Message);
        }
        catch (Exception ex)
        {
            Fail("SQL: " + ex.GetType().Name + ": " + ex.Message);
        }

        if (sqlOk)
        {
            try
            {
                using (var listener = new BrokerListener(cfg.Sql.ConnectionString, new ConsoleLog()))
                {
                    var h = listener.CheckHealthAsync(ct).GetAwaiter().GetResult();
                    if (h.BrokerEnabled) Pass("Service Broker enabled"); else Fail("Service Broker disabled (is_broker_enabled = 0)");
                    if (h.QueueExists && h.QueueReceiveEnabled) Pass("queue dbo.VBH_Sync_Queue receiving" + (h.QueueReEnabled ? " (was disabled, re-enabled)" : ""));
                    else Fail("queue dbo.VBH_Sync_Queue " + (h.QueueExists ? "disabled" : "missing"));
                    foreach (var w in h.Warnings) Warn(w);
                    listener.WaitForWakeAsync(TimeSpan.Zero, ct).GetAwaiter().GetResult();
                    Pass("RECEIVE on the queue works");
                }
            }
            catch (Exception ex)
            {
                Fail("broker: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        try
        {
            using (var api = new HttpSyncApi(cfg.Api.BaseUrl, cfg.Api.ApiKey, TimeSpan.FromSeconds(cfg.Api.TimeoutSeconds)))
            {
                var probe = new SyncItem { MssqlProductId = 1, Action = SyncActions.Updated, Barcode = PingBarcode };
                var resp = api.PostAsync(new[] { probe }, dryRun: true, ct).GetAwaiter().GetResult();
                if (resp.Outcome == ApiOutcome.Ok && resp.Results.Count == 1 && resp.Results[0].Status == SyncStatuses.SkippedUnmatched)
                    Pass("website " + cfg.Api.BaseUrl + HttpSyncApi.RoutePath + " answered the dry-run probe (skipped_unmatched)");
                else if (resp.Outcome == ApiOutcome.Ok)
                    Fail("website answered the probe with status '" + (resp.Results.FirstOrDefault()?.Status ?? "?") + "' (expected skipped_unmatched)");
                else
                    Fail("website probe: " + resp.Outcome + " HTTP " + (resp.HttpStatus?.ToString() ?? "-") + ": " + resp.Error
                        + (resp.HttpStatus == 401 ? " (API key does not match MSSQL_SYNC_API_KEY)" : resp.HttpStatus == 503 ? " (MSSQL_SYNC_API_KEY not set on the website)" : ""));
            }
        }
        catch (Exception ex)
        {
            Fail("website probe: " + ex.GetType().Name + ": " + ex.Message);
        }

        Console.WriteLine(failures == 0 ? "All checks passed." : failures + " check(s) failed.");
        return failures == 0 ? 0 : 1;
    }
}

/// <summary>`protect-secret`: reads one line from stdin (never argv, so it is not in shell history) and prints dpapi:...</summary>
internal static class ProtectSecretCommand
{
    public static int Run()
    {
        string? secret;
        if (Console.IsInputRedirected)
        {
            secret = Console.In.ReadLine();
        }
        else
        {
            Console.Error.Write("Secret (input hidden): ");
            secret = ReadHidden();
            Console.Error.WriteLine();
        }
        secret = secret?.TrimEnd('\r', '\n');
        if (string.IsNullOrEmpty(secret))
        {
            Console.Error.WriteLine("No secret given.");
            return 2;
        }
        var wrapped = SyncConfigLoader.Wrap(new DpapiSecretProtector().Protect(secret!));
        Console.WriteLine(wrapped);
        Console.Error.WriteLine("Paste this value into sync.config.json. It can only be decrypted on this PC.");
        return 0;
    }

    private static string ReadHidden()
    {
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        return sb.ToString();
    }
}
