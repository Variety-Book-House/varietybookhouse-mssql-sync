namespace Vbh.Sync.Service;

/// <summary>Options of `VbhSync.exe reconcile`.</summary>
internal sealed class ReconcileArgs
{
    public bool Baseline { get; set; }
    public bool DryRun { get; set; }
    public bool Force { get; set; }
    public int? Limit { get; set; }

    public static bool TryParse(System.Collections.Generic.IReadOnlyList<string> args, out ReconcileArgs parsed, out string error)
    {
        parsed = new ReconcileArgs();
        error = "";
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--baseline": parsed.Baseline = true; break;
                case "--dry-run": parsed.DryRun = true; break;
                case "--force": parsed.Force = true; break;
                case "--limit":
                    if (i + 1 >= args.Count || !int.TryParse(args[i + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1 || n > 100000)
                    {
                        error = "--limit needs a whole number from 1 to 100000";
                        return false;
                    }
                    parsed.Limit = n;
                    i++;
                    break;
                default:
                    error = "Unexpected argument for reconcile: " + args[i];
                    return false;
            }
        }
        if (parsed.Force && !parsed.Baseline) { error = "--force only goes with --baseline"; return false; }
        if (parsed.Limit.HasValue && parsed.Baseline) { error = "--limit does not go with --baseline"; return false; }
        return true;
    }
}
