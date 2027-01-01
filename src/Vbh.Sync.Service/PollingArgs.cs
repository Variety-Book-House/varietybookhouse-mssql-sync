namespace Vbh.Sync.Service;

/// <summary>Options of `VbhSync.exe baseline` and `VbhSync.exe catchup` (polling mode).</summary>
internal sealed class PollingArgs
{
    public bool DryRun { get; set; }
    public bool Force { get; set; }
    public int? Limit { get; set; }

    public static bool TryParse(string command, System.Collections.Generic.IReadOnlyList<string> args, out PollingArgs parsed, out string error)
    {
        parsed = new PollingArgs();
        error = "";
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--dry-run": parsed.DryRun = true; break;
                case "--force": parsed.Force = true; break;
                case "--limit":
                    if (command != "catchup") { error = "--limit only goes with catchup"; return false; }
                    if (i + 1 >= args.Count || !int.TryParse(args[i + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1 || n > 1000000)
                    {
                        error = "--limit needs a whole number from 1 to 1000000";
                        return false;
                    }
                    parsed.Limit = n;
                    i++;
                    break;
                default:
                    error = "Unexpected argument for " + command + ": " + args[i];
                    return false;
            }
        }
        return true;
    }
}
