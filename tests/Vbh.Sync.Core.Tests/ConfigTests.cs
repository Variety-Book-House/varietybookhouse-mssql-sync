using System;
using System.Data.Common;
using System.IO;
using Newtonsoft.Json.Linq;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class ConfigTests
{
    private readonly ReverseProtector _p = new ReverseProtector();

    private string Json(string cs = "Server=.;Database=DB;User Id=vbh_sync;Password=PWD_TOKEN;", string apiKey = "API_TOKEN", string baseUrl = "https://www.varietybookhouse.com", string sync = "")
    {
        var pwd = "dpapi:" + _p.Protect("s3cr=t;pa'ss");
        var key = "dpapi:" + _p.Protect("key-123");
        return "{ \"sql\": { \"connectionString\": " + JValue(cs.Replace("PWD_TOKEN", pwd)) + ", \"instanceName\": \"MSSQLSERVER\" },"
            + " \"api\": { \"baseUrl\": " + JValue(baseUrl) + ", \"apiKey\": " + JValue(apiKey.Replace("API_TOKEN", key)) + ", \"timeoutSeconds\": 60 }"
            + (sync.Length > 0 ? ", \"sync\": {" + sync + "}" : "") + " }";
    }

    private static string JValue(string s) => new JValue(s).ToString(Newtonsoft.Json.Formatting.None);

    [Fact]
    public void Example_config_parses_with_defaults()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "sync.config.example.json");
        var json = File.ReadAllText(path).Replace("dpapi:PASTE_OUTPUT_OF_PROTECT_SECRET", "dpapi:" + _p.Protect("x"));
        var c = SyncConfigLoader.LoadJson(json, _p).Config;
        Assert.Equal("https://www.varietybookhouse.com", c.Api.BaseUrl);
        Assert.Equal("x", c.Api.ApiKey);
        Assert.Equal(100, c.Sync.BatchSize);
        Assert.Equal(5, c.Sync.DebounceSeconds);
        Assert.Equal(5, c.Sync.SafetyPollMinutes);
        Assert.Equal(3, c.Sync.MaxAttempts);
        Assert.Equal("MSSQLSERVER", c.Sql.InstanceName);
    }

    [Fact]
    public void Secrets_are_decrypted_and_password_with_special_characters_survives()
    {
        var loaded = SyncConfigLoader.LoadJson(Json(), _p);
        Assert.Equal("key-123", loaded.Config.Api.ApiKey);
        var b = new DbConnectionStringBuilder { ConnectionString = loaded.Config.Sql.ConnectionString };
        Assert.Equal("s3cr=t;pa'ss", b["Password"]);
        Assert.Equal("vbh_sync", b["User Id"]);
        Assert.Equal("VbhProductSync", b["Application Name"]);
        Assert.Empty(loaded.Warnings);
    }

    [Fact]
    public void Pwd_keyword_is_also_expanded()
    {
        var loaded = SyncConfigLoader.LoadJson(Json(cs: "Server=.;Database=DB;UID=u;PWD=PWD_TOKEN"), _p);
        var b = new DbConnectionStringBuilder { ConnectionString = loaded.Config.Sql.ConnectionString };
        Assert.Equal("s3cr=t;pa'ss", b["PWD"]);
    }

    [Fact]
    public void Plaintext_secrets_load_with_warnings()
    {
        var loaded = SyncConfigLoader.LoadJson(Json(cs: "Server=.;Database=DB;User Id=u;Password=plain", apiKey: "plainkey"), _p);
        Assert.Equal("plainkey", loaded.Config.Api.ApiKey);
        Assert.Equal(2, loaded.Warnings.Count);
        Assert.All(loaded.Warnings, w => Assert.DoesNotContain("plain", w.Replace("plain text", "")));
    }

    [Fact]
    public void Undecryptable_secret_gives_clear_error_without_the_value()
    {
        var json = Json(apiKey: "dpapi:not-base64!!");
        var ex = Assert.Throws<ConfigException>(() => SyncConfigLoader.LoadJson(json, _p));
        Assert.Contains("api.apiKey could not be decrypted", ex.Message);
        Assert.DoesNotContain("not-base64", ex.Message);
    }

    [Theory]
    [InlineData("http://www.varietybookhouse.com", "https")]
    [InlineData("ftp://x", "http(s)")]
    [InlineData("not a url", "http(s)")]
    [InlineData("", "required")]
    public void Base_url_is_validated(string url, string expected)
    {
        var ex = Assert.Throws<ConfigException>(() => SyncConfigLoader.LoadJson(Json(baseUrl: url), _p));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Http_is_allowed_for_localhost()
    {
        var c = SyncConfigLoader.LoadJson(Json(baseUrl: "http://127.0.0.1:3000"), _p).Config;
        Assert.Equal("http://127.0.0.1:3000", c.Api.BaseUrl);
    }

    [Theory]
    [InlineData("\"batchSize\": 0", "sync.batchSize")]
    [InlineData("\"batchSize\": 201", "sync.batchSize")]
    [InlineData("\"maxAttempts\": 0", "sync.maxAttempts")]
    [InlineData("\"safetyPollMinutes\": 0", "sync.safetyPollMinutes")]
    [InlineData("\"logReadLimit\": 5000", "sync.logReadLimit")]
    public void Ranges_are_validated(string sync, string field)
    {
        var ex = Assert.Throws<ConfigException>(() => SyncConfigLoader.LoadJson(Json(sync: sync), _p));
        Assert.Contains(field, ex.Message);
    }

    [Fact]
    public void Missing_sections_and_bad_json_are_reported()
    {
        Assert.Contains("sql.connectionString", Assert.Throws<ConfigException>(() => SyncConfigLoader.LoadJson("{}", _p)).Message);
        Assert.Contains("not valid JSON", Assert.Throws<ConfigException>(() => SyncConfigLoader.LoadJson("{ nope", _p)).Message);
        Assert.Contains("not found", Assert.Throws<ConfigException>(() => SyncConfigLoader.LoadFile("/nonexistent/sync.config.json", _p)).Message);
    }

    [Fact]
    public void Debounce_max_is_raised_to_debounce()
    {
        var c = SyncConfigLoader.LoadJson(Json(sync: "\"debounceSeconds\": 20, \"debounceMaxSeconds\": 10"), _p).Config;
        Assert.Equal(20, c.Sync.DebounceMaxSeconds);
        Assert.Equal(TimeSpan.FromSeconds(20), c.ToLoopOptions().DebounceMax);
    }

    [Fact]
    public void Wrap_and_is_protected()
    {
        Assert.Equal("dpapi:abc", SyncConfigLoader.Wrap("abc"));
        Assert.True(SyncConfigLoader.IsProtected("DPAPI:abc"));
        Assert.False(SyncConfigLoader.IsProtected("abc"));
    }
}

public class ReconcileConfigTests
{
    private readonly ReverseProtector _p = new ReverseProtector();

    private string Json(string reconcile = "") =>
        "{ \"sql\": { \"connectionString\": \"Server=.;Database=DB;User Id=u;Password=dpapi:" + _p.Protect("pw") + "\" },"
        + " \"api\": { \"baseUrl\": \"https://www.varietybookhouse.com\", \"apiKey\": \"dpapi:" + _p.Protect("k") + "\" }"
        + (reconcile.Length > 0 ? ", \"reconcile\": {" + reconcile + "}" : "") + " }";

    [Fact]
    public void Defaults_are_enabled_at_0300_with_a_cap_of_5000()
    {
        var c = SyncConfigLoader.LoadJson(Json(), _p).Config;
        var o = c.ToReconcileOptions();
        Assert.True(o.Enabled);
        Assert.Equal(TimeSpan.FromHours(3), o.TimeOfDay);
        Assert.Equal(5000, o.MaxEnqueue);
    }

    [Fact]
    public void Values_are_read_from_the_reconcile_section()
    {
        var c = SyncConfigLoader.LoadJson(Json("\"enabled\": false, \"timeOfDay\": \"23:45\", \"maxEnqueue\": 250"), _p).Config;
        var o = c.ToReconcileOptions();
        Assert.False(o.Enabled);
        Assert.Equal(new TimeSpan(23, 45, 0), o.TimeOfDay);
        Assert.Equal(250, o.MaxEnqueue);
    }

    [Theory]
    [InlineData("\"timeOfDay\": \"24:00\"")]
    [InlineData("\"timeOfDay\": \"3am\"")]
    [InlineData("\"timeOfDay\": \"\"")]
    [InlineData("\"maxEnqueue\": 0")]
    [InlineData("\"maxEnqueue\": 100001")]
    public void Invalid_values_are_rejected(string reconcile)
    {
        Assert.Throws<ConfigException>(() => SyncConfigLoader.LoadJson(Json(reconcile), _p));
    }

    [Fact]
    public void The_example_config_documents_the_reconcile_section()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "sync.config.example.json");
        var json = File.ReadAllText(path).Replace("dpapi:PASTE_OUTPUT_OF_PROTECT_SECRET", "dpapi:" + _p.Protect("x"));
        var o = SyncConfigLoader.LoadJson(json, _p).Config.ToReconcileOptions();
        Assert.True(o.Enabled);
        Assert.Equal(TimeSpan.FromHours(3), o.TimeOfDay);
        Assert.Equal(5000, o.MaxEnqueue);
    }
}
