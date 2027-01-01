using System;
using System.IO;
using System.Net;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;

namespace Vbh.Sync.Service;

internal static class Program
{
    private const string Usage = @"VbhSync - Variety Book House product sync (MSSQL -> website)

Usage: VbhSync.exe [mode] [options] [--config <path>]

Modes (config ""mode"": ""polling"" is the default and reads the billing database only; ""triggers"" uses sql/install.sql):
  (none)           run as the Windows service (started by the Service Control Manager)
  --console        run the service loop in this console; Ctrl+C stops it (also: run)
  --once           polling: one full pass now, sending what is new or changed; triggers: drain the change log once
  --dry-run        polling: plan only (counts), sends nothing and writes nothing;
                   triggers: one cycle with ?dryRun=1; prints what the website would do; changes nothing
  check            polling: verify config, SELECT access, state file and the website route;
                   triggers: config, SQL, change log, Service Broker and the website route
  baseline         polling: record the CURRENT state as ""already synced"" without sending anything (install day, when the
                   website already has the catalogue). Refused if a baseline exists unless --force. --dry-run shows the count
  catchup          polling: send EVERY product once as ""created"" (after a lost state file, or for a website that is empty),
                   then record the baseline. options: --dry-run, --limit <n>, --force (needed when a baseline exists)
  reconcile        (triggers mode only) find products whose data differs from what was last synced (changes the triggers
                   missed) and put them into the change log; the normal sync then sends them
                   options: --dry-run   only report the counts, change nothing
                            --limit <n> enqueue at most n products (default reconcile.maxEnqueue)
                   reconcile --baseline   record the CURRENT state as ""already synced"" (enqueues nothing);
                            run once after the website is in sync; a repeat needs --force
  protect-secret   read a secret from stdin and print its dpapi: form for sync.config.json
  install          install the Windows service (run as Administrator)
  uninstall        stop and remove the Windows service (run as Administrator)
  --help           this text

Config defaults to sync.config.json next to VbhSync.exe.";

    private static int Main(string[] args)
    {
        // .NET Framework on Windows 7-era machines does not offer TLS 1.2 by default.
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

        string? configPath = null;
        string? mode = null;
        var extra = new System.Collections.Generic.List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--config")
            {
                if (i + 1 >= args.Length) { Console.Error.WriteLine("--config needs a path"); return 2; }
                configPath = args[++i];
            }
            else if (mode == null) mode = a.ToLowerInvariant();
            else extra.Add(a);
        }
        // Only `reconcile`, `baseline` and `catchup` take options; everything else rejects stray arguments.
        if (mode != "reconcile" && mode != "baseline" && mode != "catchup" && extra.Count > 0) { Console.Error.WriteLine("Unexpected argument: " + extra[0]); return 2; }
        configPath = Path.GetFullPath(configPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, SyncConfigLoader.DefaultFileName));

        try
        {
            switch (mode)
            {
                case null:
                    if (Environment.UserInteractive)
                    {
                        Console.WriteLine(Usage);
                        return 2;
                    }
                    ServiceBase.Run(new VbhSyncService(configPath));
                    return 0;
                case "--console":
                case "run":
                    return RunConsole(configPath);
                case "--once":
                    return RunOnce(configPath, dryRun: false);
                case "--dry-run":
                    return RunOnce(configPath, dryRun: true);
                case "check":
                    return CheckCommand.Run(configPath);
                case "baseline":
                case "catchup":
                    if (!PollingArgs.TryParse(mode, extra, out var pollingArgs, out var pollingError))
                    {
                        Console.Error.WriteLine(pollingError);
                        return 2;
                    }
                    return RunPollingCommand(configPath, mode, pollingArgs);
                case "reconcile":
                    if (!RequireMode(configPath, SyncModes.Triggers, "reconcile")) return 2;
                    if (!ReconcileArgs.TryParse(extra, out var reconcileArgs, out var parseError))
                    {
                        Console.Error.WriteLine(parseError);
                        return 2;
                    }
                    return ReconcileCommand.Run(configPath, reconcileArgs);
                case "protect-secret":
                    return ProtectSecretCommand.Run();
                case "install":
                    return ServiceSetup.Install(configPath);
                case "uninstall":
                    return ServiceSetup.Uninstall();
                case "--help":
                case "-h":
                case "/?":
                    Console.WriteLine(Usage);
                    return 0;
                default:
                    Console.Error.WriteLine("Unknown mode: " + mode);
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (ConfigException ex)
        {
            Console.Error.WriteLine("CONFIG ERROR: " + ex.Message);
            return 3;
        }
    }

    private static int RunConsole(string configPath)
    {
        using (var host = SyncHost.Create(configPath, console: true))
        using (var cts = new CancellationTokenSource())
        {
            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                host.Log.Info("Ctrl+C received, stopping...");
                cts.Cancel();
            };
            host.RunLoopAsync(cts.Token).GetAwaiter().GetResult();
        }
        return 0;
    }

    /// <summary>baseline / catchup exist only in polling mode.</summary>
    private static int RunPollingCommand(string configPath, string mode, PollingArgs args)
    {
        if (!RequireMode(configPath, SyncModes.Polling, mode)) return 2;
        return mode == "baseline" ? PollingCommands.Baseline(configPath, args) : PollingCommands.Catchup(configPath, args);
    }

    /// <summary>Loads the config just to read "mode"; prints a clear message and returns false when the command does not fit it.</summary>
    private static bool RequireMode(string configPath, string required, string command)
    {
        var loaded = SyncConfigLoader.LoadFile(configPath, new DpapiSecretProtector());
        if (string.Equals(loaded.Config.Mode, required, StringComparison.OrdinalIgnoreCase)) return true;
        Console.Error.WriteLine("'" + command + "' is only available in mode \"" + required + "\"; this config has mode \"" + loaded.Config.Mode + "\".");
        return false;
    }

    private static int RunOnce(string configPath, bool dryRun)
    {
        var loaded = SyncConfigLoader.LoadFile(configPath, new DpapiSecretProtector());
        if (loaded.Config.IsPolling) return dryRun ? PollingCommands.DryRun(configPath) : PollingCommands.RunOnce(configPath);
        using (var host = SyncHost.Create(configPath, console: true))
        {
            if (dryRun)
            {
                var r = host.Engine.RunCycleAsync(true, CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine(r.ToString());
                Console.WriteLine("Dry run: nothing was changed in MSSQL or on the website.");
                return r.Succeeded ? 0 : 1;
            }
            var ok = host.Loop.DrainAsync(CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(ok ? "Drain finished." : "Drain stopped on an error; see above.");
            return ok ? 0 : 1;
        }
    }
}
