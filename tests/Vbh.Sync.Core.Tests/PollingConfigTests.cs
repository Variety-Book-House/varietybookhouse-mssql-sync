using System;
using System.IO;
using Vbh.Sync.Core;
using Vbh.Sync.Service;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class PollingConfigTests
{
    private readonly ReverseProtector _p = new ReverseProtector();

    private string Json(string extra = "")
    {
        var pwd = "dpapi:" + _p.Protect("pw");
        var key = "dpapi:" + _p.Protect("key");
        return "{ " + extra + " \"sql\": { \"connectionString\": \"Server=.;Database=DB;User Id=vbh_reader;Password=" + pwd + ";\" },"
            + " \"api\": { \"baseUrl\": \"https://www.varietybookhouse.com\", \"apiKey\": \"" + key + "\" } }";
    }

    private SyncConfig Load(string extra = "") => SyncConfigLoader.LoadJson(Json(extra), _p).Config;

    [Fact]
    public void Polling_is_the_default_mode()
    {
        var c = Load();
        Assert.Equal(SyncModes.Polling, c.Mode);
        Assert.True(c.IsPolling);
        Assert.Equal(60, c.Polling.IntervalSeconds);
        Assert.Equal(60, c.Polling.FullScanMinutes);
        Assert.Equal(5000, c.Polling.MaxPerCycle);
        var o = c.ToPollingOptions();
        Assert.Equal(TimeSpan.FromSeconds(60), o.Interval);
        Assert.Equal(TimeSpan.FromMinutes(60), o.FullScanInterval);
        Assert.Equal(5000, o.MaxPerCycle);
    }

    [Theory]
    [InlineData("triggers", false)]
    [InlineData("Triggers", false)]
    [InlineData("polling", true)]
    [InlineData(" POLLING ", true)]
    public void Mode_is_accepted_case_insensitively(string mode, bool polling)
    {
        var c = Load("\"mode\": \"" + mode + "\",");
        Assert.Equal(polling, c.IsPolling);
        Assert.Equal(mode.Trim().ToLowerInvariant(), c.Mode);
    }

    [Fact]
    public void A_null_or_blank_mode_falls_back_to_polling()
    {
        Assert.True(Load("\"mode\": null,").IsPolling);
        Assert.True(Load("\"mode\": \"\",").IsPolling);
    }

    [Fact]
    public void An_unknown_mode_is_rejected()
    {
        var ex = Assert.Throws<ConfigException>(() => Load("\"mode\": \"magic\","));
        Assert.Contains("polling", ex.Message);
        Assert.Contains("triggers", ex.Message);
    }

    [Theory]
    [InlineData("intervalSeconds", 4)]
    [InlineData("intervalSeconds", 86401)]
    [InlineData("fullScanMinutes", 0)]
    [InlineData("fullScanMinutes", 10081)]
    [InlineData("maxPerCycle", 0)]
    [InlineData("maxPerCycle", 100001)]
    public void Polling_values_are_range_checked(string key, int value)
    {
        var ex = Assert.Throws<ConfigException>(() => Load("\"polling\": { \"" + key + "\": " + value + " },"));
        Assert.Contains("polling." + key, ex.Message);
    }

    [Fact]
    public void Polling_values_can_be_overridden()
    {
        var c = Load("\"polling\": { \"intervalSeconds\": 30, \"fullScanMinutes\": 15, \"maxPerCycle\": 200, \"stateFile\": \"D:\\\\data\\\\vbh.state\" },");
        Assert.Equal(30, c.Polling.IntervalSeconds);
        Assert.Equal(15, c.Polling.FullScanMinutes);
        Assert.Equal(200, c.Polling.MaxPerCycle);
        Assert.Equal("D:\\data\\vbh.state", c.ResolveStateFile());
    }

    [Fact]
    public void The_state_file_defaults_to_program_data_and_expands_variables()
    {
        var c = Load();
        Assert.EndsWith(Path.Combine("VbhSync", "polling-state.bin"), c.ResolveStateFile());
        Environment.SetEnvironmentVariable("VBH_TEST_DIR", "/tmp/vbh-x");
        try
        {
            var d = Load("\"polling\": { \"stateFile\": \"%VBH_TEST_DIR%/s.bin\" },");
            Assert.Equal("/tmp/vbh-x/s.bin", d.ResolveStateFile());
        }
        finally
        {
            Environment.SetEnvironmentVariable("VBH_TEST_DIR", null);
        }
    }

    [Fact]
    public void Triggers_mode_keeps_its_reconcile_settings()
    {
        var c = Load("\"mode\": \"triggers\", \"reconcile\": { \"enabled\": true, \"timeOfDay\": \"02:30\", \"maxEnqueue\": 77 },");
        Assert.False(c.IsPolling);
        Assert.Equal(77, c.ToReconcileOptions().MaxEnqueue);
        Assert.Equal(new TimeSpan(2, 30, 0), c.ToReconcileOptions().TimeOfDay);
    }

    [Fact]
    public void The_example_config_is_polling_and_documents_the_polling_section()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "sync.config.example.json");
        var json = File.ReadAllText(path).Replace("dpapi:PASTE_OUTPUT_OF_PROTECT_SECRET", "dpapi:" + _p.Protect("x"));
        var c = SyncConfigLoader.LoadJson(json, _p).Config;
        Assert.True(c.IsPolling);
        Assert.Equal(60, c.Polling.IntervalSeconds);
        Assert.Equal(60, c.Polling.FullScanMinutes);
        Assert.Equal(5000, c.Polling.MaxPerCycle);
        Assert.Contains("\"mode\": \"polling\"", File.ReadAllText(path));
        Assert.DoesNotContain("vbh_sync", File.ReadAllText(path));   // the example uses the read-only login
    }

    [Fact]
    public void Secrets_never_appear_in_the_validation_errors()
    {
        var ex = Assert.Throws<ConfigException>(() => Load("\"polling\": { \"maxPerCycle\": 0 },"));
        Assert.DoesNotContain("key", ex.Message.Replace("polling.maxPerCycle", ""));
        Assert.DoesNotContain("pw", ex.Message.Replace("maxPerCycle", ""));
    }

    // ------------------------------------------------------------------ command line

    [Fact]
    public void Baseline_and_catchup_arguments_parse()
    {
        Assert.True(PollingArgs.TryParse("baseline", new[] { "--dry-run", "--force" }, out var a, out _));
        Assert.True(a.DryRun && a.Force);
        Assert.True(PollingArgs.TryParse("catchup", new[] { "--limit", "250", "--dry-run" }, out var b, out _));
        Assert.Equal(250, b.Limit);
        Assert.True(b.DryRun);
        Assert.True(PollingArgs.TryParse("catchup", new string[0], out var c, out _));
        Assert.Null(c.Limit);
    }

    [Theory]
    [InlineData("baseline", "--limit", "5")]
    [InlineData("catchup", "--limit", "0")]
    [InlineData("catchup", "--limit", "abc")]
    [InlineData("catchup", "--limit", "-3")]
    [InlineData("catchup", "--nope", "")]
    public void Bad_arguments_are_rejected(string command, string a1, string a2)
    {
        var args = a2.Length == 0 ? new[] { a1 } : new[] { a1, a2 };
        Assert.False(PollingArgs.TryParse(command, args, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void A_limit_without_a_number_is_rejected()
    {
        Assert.False(PollingArgs.TryParse("catchup", new[] { "--limit" }, out _, out var error));
        Assert.Contains("--limit", error);
    }
}
