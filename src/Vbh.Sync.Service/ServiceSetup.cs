using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using Vbh.Sync.Core;

namespace Vbh.Sync.Service;

/// <summary>install / uninstall through sc.exe (supports delayed auto-start and recovery actions).</summary>
internal static class ServiceSetup
{
    public const string DisplayName = "Variety Book House - Product Sync";
    public const string Description = "Pushes new products and stock changes from the billing SQL Server (read-only) to www.varietybookhouse.com.";
    private const string LocalServiceSid = "*S-1-5-19";

    public static int Install(string configPath)
    {
        if (!IsAdmin()) { Console.Error.WriteLine("Run this from an Administrator command prompt."); return 4; }

        // Read the instance name for the dependency; the config must load before installing.
        var loaded = SyncConfigLoader.LoadFile(configPath, new DpapiSecretProtector());
        var instance = loaded.Config.Sql.InstanceName.Trim();
        var dependency = string.Equals(instance, "MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "MSSQLSERVER" : "MSSQL$" + instance;

        var exe = Assembly.GetExecutingAssembly().Location;
        var defaultConfig = Path.Combine(Path.GetDirectoryName(exe)!, SyncConfigLoader.DefaultFileName);
        var binPath = "\"" + exe + "\"";
        if (!string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(defaultConfig), StringComparison.OrdinalIgnoreCase))
            binPath += " --config \"" + configPath + "\"";

        var rc = Sc("create " + VbhSyncService.Name
            + " binPath= " + Quote(binPath)
            + " start= delayed-auto"
            + " obj= \"NT AUTHORITY\\LocalService\""
            + " DisplayName= " + Quote(DisplayName)
            + " depend= " + dependency);
        if (rc != 0) return rc;
        Sc("description " + VbhSyncService.Name + " " + Quote(Description));
        // Restart after 1 min, 5 min, 15 min; reset the failure count after a day.
        Sc("failure " + VbhSyncService.Name + " reset= 86400 actions= restart/60000/restart/300000/restart/900000");
        Sc("failureflag " + VbhSyncService.Name + " 1");

        try
        {
            if (!EventLog.SourceExists(EventLogSink.Source)) EventLog.CreateEventSource(EventLogSink.Source, "Application");
            Console.WriteLine("Event Log source " + EventLogSink.Source + " ready.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("WARN could not create the Event Log source: " + ex.Message);
        }

        // LocalService must be able to write its log files.
        var dataDir = Path.GetDirectoryName(SyncHost.LogDirectory)!;
        Directory.CreateDirectory(SyncHost.LogDirectory);
        Run("icacls.exe", Quote(dataDir) + " /grant " + LocalServiceSid + ":(OI)(CI)M");

        if (loaded.Config.IsPolling)
        {
            // Polling mode installs nothing in SQL Server (no script to run). It only needs a folder for its state file.
            var stateDir = Path.GetDirectoryName(loaded.Config.ResolveStateFile());
            if (!string.IsNullOrEmpty(stateDir) && !string.Equals(Path.GetFullPath(stateDir), Path.GetFullPath(dataDir), StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(stateDir);
                Run("icacls.exe", Quote(stateDir) + " /grant " + LocalServiceSid + ":(OI)(CI)M");
            }
            Console.WriteLine("Mode polling: nothing was or needs to be installed in the billing database.");
            Console.WriteLine("Before starting, record where the sync begins: 'VbhSync.exe baseline' (website already filled) or 'VbhSync.exe catchup'. The service sends nothing until then.");
        }

        Console.WriteLine("Installed " + VbhSyncService.Name + " (depends on " + dependency + "). Start it with: sc start " + VbhSyncService.Name);
        return 0;
    }

    public static int Uninstall()
    {
        if (!IsAdmin()) { Console.Error.WriteLine("Run this from an Administrator command prompt."); return 4; }
        Sc("stop " + VbhSyncService.Name);
        var rc = Sc("delete " + VbhSyncService.Name);
        Console.WriteLine(rc == 0 ? "Removed " + VbhSyncService.Name + ". Logs are kept in " + SyncHost.LogDirectory + "." : "sc delete failed (" + rc + ").");
        return rc;
    }

    private static bool IsAdmin()
    {
        using (var id = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    private static int Sc(string args) => Run("sc.exe", args);

    private static int Run(string file, string args)
    {
        Console.WriteLine("> " + file + " " + args);
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using (var p = Process.Start(psi)!)
        {
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (!string.IsNullOrWhiteSpace(output)) Console.WriteLine(output.Trim());
            return p.ExitCode;
        }
    }
}
