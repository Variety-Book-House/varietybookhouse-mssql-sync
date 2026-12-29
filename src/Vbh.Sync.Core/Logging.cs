using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Vbh.Sync.Core;

public static class LogFormat
{
    /// <summary>Exception text for logs: type, message and stack, recursively. Never contains request bodies.</summary>
    public static string Describe(Exception ex, bool stack)
    {
        var sb = new StringBuilder();
        var cur = ex;
        var depth = 0;
        while (cur != null && depth < 5)
        {
            if (depth > 0) sb.Append(" ---> ");
            sb.Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        if (stack && ex.StackTrace != null) sb.AppendLine().Append(ex.StackTrace);
        return sb.ToString();
    }

    public static string Line(DateTime local, string level, string message) =>
        local.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [" + level + "] " + message;
}

/// <summary>Daily rolling text log: sync-yyyyMMdd.log, files older than RetainDays deleted. Never throws.</summary>
public sealed class RollingFileLog : ISyncLog
{
    private readonly string _dir;
    private readonly int _retainDays;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new object();
    private DateTime _currentDay = DateTime.MinValue;

    public RollingFileLog(string directory, int retainDays = 14, Func<DateTime>? now = null)
    {
        _dir = directory;
        _retainDays = retainDays;
        _now = now ?? (() => DateTime.Now);
    }

    public string Directory => _dir;

    public void Info(string message) => Write("INFO", message, null);
    public void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    public string PathFor(DateTime day) => Path.Combine(_dir, "sync-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");

    private void Write(string level, string message, Exception? ex)
    {
        try
        {
            var now = _now();
            var text = ex == null ? message : message + " | " + LogFormat.Describe(ex, stack: level == "ERROR");
            lock (_gate)
            {
                if (now.Date != _currentDay)
                {
                    System.IO.Directory.CreateDirectory(_dir);
                    _currentDay = now.Date;
                    Prune(now.Date);
                }
                File.AppendAllText(PathFor(now), LogFormat.Line(now, level, text) + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // logging must never take the service down
        }
    }

    private void Prune(DateTime today)
    {
        try
        {
            var cutoff = today.AddDays(-(_retainDays - 1));
            foreach (var f in System.IO.Directory.GetFiles(_dir, "sync-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                if (name.Length != 13) continue;
                if (DateTime.TryParseExact(name.Substring(5), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < cutoff)
                {
                    File.Delete(f);
                }
            }
        }
        catch
        {
        }
    }
}

public sealed class ConsoleLog : ISyncLog
{
    public void Info(string message) => Write("INFO", message, null);
    public void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            var text = ex == null ? message : message + " | " + LogFormat.Describe(ex, stack: false);
            var line = LogFormat.Line(DateTime.Now, level, text);
            if (level == "INFO") Console.Out.WriteLine(line); else Console.Error.WriteLine(line);
        }
        catch
        {
        }
    }
}

public sealed class CompositeLog : ISyncLog
{
    private readonly IReadOnlyList<ISyncLog> _sinks;

    public CompositeLog(params ISyncLog[] sinks) => _sinks = sinks;

    public void Info(string message) { foreach (var s in _sinks) Safe(() => s.Info(message)); }
    public void Warn(string message, Exception? ex = null) { foreach (var s in _sinks) Safe(() => s.Warn(message, ex)); }
    public void Error(string message, Exception? ex = null) { foreach (var s in _sinks) Safe(() => s.Error(message, ex)); }

    private static void Safe(Action a)
    {
        try { a(); } catch { }
    }
}
