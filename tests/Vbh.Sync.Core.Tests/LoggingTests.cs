using System;
using System.IO;
using System.Linq;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class LoggingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vbhsync-logtest-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Writes_daily_files_and_prunes_after_14_days()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "sync-20250101.log");
        var keep = Path.Combine(_dir, "sync-20251220.log");
        var other = Path.Combine(_dir, "unrelated.txt");
        File.WriteAllText(old, "x");
        File.WriteAllText(keep, "x");
        File.WriteAllText(other, "x");

        var now = new DateTime(2026, 1, 2, 10, 0, 0);
        var log = new RollingFileLog(_dir, 14, () => now);
        log.Info("hello");
        log.Error("boom", new InvalidOperationException("bad"));
        now = now.AddDays(1);
        log.Warn("next day");

        Assert.False(File.Exists(old));
        Assert.False(File.Exists(keep)); // 2025-12-20 is older than 14 days before 2026-01-02
        Assert.True(File.Exists(other));
        var day1 = File.ReadAllLines(log.PathFor(new DateTime(2026, 1, 2)));
        Assert.Contains(day1, l => l.Contains("[INFO] hello"));
        Assert.Contains(day1, l => l.Contains("[ERROR] boom | InvalidOperationException: bad"));
        Assert.Contains("[WARN] next day", File.ReadAllText(log.PathFor(new DateTime(2026, 1, 3))));
    }

    [Fact]
    public void Never_throws_when_directory_is_unwritable()
    {
        var file = Path.Combine(Path.GetTempPath(), "vbhsync-notadir-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "x");
        try
        {
            var log = new RollingFileLog(Path.Combine(file, "logs"));
            log.Info("x");
            log.Error("y", new Exception("z"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Composite_swallows_sink_failures()
    {
        var good = new ListLog();
        var log = new CompositeLog(new ThrowingLog(), good);
        log.Warn("w");
        Assert.Single(good.Lines);
    }

    private sealed class ThrowingLog : ISyncLog
    {
        public void Info(string message) => throw new Exception();
        public void Warn(string message, Exception? ex = null) => throw new Exception();
        public void Error(string message, Exception? ex = null) => throw new Exception();
    }
}
