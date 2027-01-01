using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using Newtonsoft.Json;

namespace Vbh.Sync.Core;

public sealed class SyncConfig
{
    /// <summary>"polling" (default: read-only, nothing is installed in the billing database) or "triggers" (sql/install.sql).</summary>
    [JsonProperty("mode")] public string Mode { get; set; } = SyncModes.Polling;
    [JsonProperty("sql")] public SqlSection Sql { get; set; } = new SqlSection();
    [JsonProperty("api")] public ApiSection Api { get; set; } = new ApiSection();
    [JsonProperty("sync")] public SyncSection Sync { get; set; } = new SyncSection();
    [JsonProperty("reconcile")] public ReconcileSection Reconcile { get; set; } = new ReconcileSection();
    [JsonProperty("polling")] public PollingSection Polling { get; set; } = new PollingSection();

    public bool IsPolling => string.Equals(Mode, SyncModes.Polling, StringComparison.OrdinalIgnoreCase);

    public sealed class SqlSection
    {
        [JsonProperty("connectionString")] public string ConnectionString { get; set; } = "";
        /// <summary>SQL Server instance name; "MSSQLSERVER" for the default instance. Used for the service dependency.</summary>
        [JsonProperty("instanceName")] public string InstanceName { get; set; } = "MSSQLSERVER";
    }

    public sealed class ApiSection
    {
        [JsonProperty("baseUrl")] public string BaseUrl { get; set; } = "";
        [JsonProperty("apiKey")] public string ApiKey { get; set; } = "";
        [JsonProperty("timeoutSeconds")] public int TimeoutSeconds { get; set; } = 60;
    }

    public sealed class SyncSection
    {
        [JsonProperty("batchSize")] public int BatchSize { get; set; } = 100;
        [JsonProperty("debounceSeconds")] public int DebounceSeconds { get; set; } = 5;
        /// <summary>Upper bound on the debounce while wakes keep arriving.</summary>
        [JsonProperty("debounceMaxSeconds")] public int DebounceMaxSeconds { get; set; } = 30;
        [JsonProperty("safetyPollMinutes")] public int SafetyPollMinutes { get; set; } = 5;
        [JsonProperty("maxAttempts")] public int MaxAttempts { get; set; } = 3;
        /// <summary>Log rows read per cycle (kept under SQL Server's 2100-parameter limit).</summary>
        [JsonProperty("logReadLimit")] public int LogReadLimit { get; set; } = 1000;
    }

    /// <summary>The nightly job that finds changes the triggers missed (see README, "Nightly reconcile").</summary>
    public sealed class ReconcileSection
    {
        /// <summary>When true the service runs the job daily, but only once a baseline exists.</summary>
        [JsonProperty("enabled")] public bool Enabled { get; set; } = true;
        /// <summary>Local time of day, 24 h "HH:mm".</summary>
        [JsonProperty("timeOfDay")] public string TimeOfDay { get; set; } = ReconcileOptions.DefaultTimeOfDay;
        /// <summary>Most products one run may enqueue; the rest waits for the next run.</summary>
        [JsonProperty("maxEnqueue")] public int MaxEnqueue { get; set; } = ReconcileOptions.DefaultMaxEnqueue;
    }

    /// <summary>Only used when mode is "polling" (see README, "Polling mode").</summary>
    public sealed class PollingSection
    {
        /// <summary>Seconds between change probes.</summary>
        [JsonProperty("intervalSeconds")] public int IntervalSeconds { get; set; } = PollingOptions.DefaultIntervalSeconds;
        /// <summary>The full pass runs at least this often, whatever the probe says.</summary>
        [JsonProperty("fullScanMinutes")] public int FullScanMinutes { get; set; } = PollingOptions.DefaultFullScanMinutes;
        /// <summary>Most products one round may send.</summary>
        [JsonProperty("maxPerCycle")] public int MaxPerCycle { get; set; } = PollingOptions.DefaultMaxPerCycle;
        /// <summary>Where the polling state is kept; empty = %ProgramData%\VbhSync\polling-state.bin. Environment variables such as %ProgramData% are expanded.</summary>
        [JsonProperty("stateFile")] public string StateFile { get; set; } = "";
    }

    public SyncEngineOptions ToEngineOptions() => new SyncEngineOptions
    {
        BatchSize = Sync.BatchSize,
        LogReadLimit = Sync.LogReadLimit,
        MaxAttempts = Sync.MaxAttempts,
    };

    public ReconcileOptions ToReconcileOptions()
    {
        // Validate() has already checked the time of day.
        ReconcileOptions.TryParseTimeOfDay(Reconcile.TimeOfDay, out var tod);
        return new ReconcileOptions { Enabled = Reconcile.Enabled, TimeOfDay = tod, MaxEnqueue = Reconcile.MaxEnqueue };
    }

    public PollingOptions ToPollingOptions() => new PollingOptions
    {
        Interval = TimeSpan.FromSeconds(Polling.IntervalSeconds),
        FullScanInterval = TimeSpan.FromMinutes(Polling.FullScanMinutes),
        MaxPerCycle = Polling.MaxPerCycle,
    };

    /// <summary>The configured state file with environment variables expanded, or the default under %ProgramData%.</summary>
    public string ResolveStateFile()
    {
        var configured = Polling.StateFile?.Trim();
        return string.IsNullOrEmpty(configured) ? DefaultStateFile() : Environment.ExpandEnvironmentVariables(configured);
    }

    public static string DefaultStateFile() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VbhSync", "polling-state.bin");

    public SyncLoopOptions ToLoopOptions() => new SyncLoopOptions
    {
        Debounce = TimeSpan.FromSeconds(Sync.DebounceSeconds),
        DebounceMax = TimeSpan.FromSeconds(Sync.DebounceMaxSeconds),
        SafetyPoll = TimeSpan.FromMinutes(Sync.SafetyPollMinutes),
    };
}

public sealed class ConfigException : Exception
{
    public ConfigException(string message) : base(message) { }
}

public sealed class LoadedConfig
{
    public LoadedConfig(SyncConfig config, IReadOnlyList<string> warnings)
    {
        Config = config;
        Warnings = warnings;
    }

    /// <summary>Config with secrets decrypted. Never log its connection string or API key.</summary>
    public SyncConfig Config { get; }
    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>
/// Loads sync.config.json. Secrets may be written as "dpapi:&lt;base64&gt;" (output of
/// <c>VbhSync.exe protect-secret</c>) and are decrypted through <see cref="ISecretProtector"/>:
/// - api.apiKey: the whole value;
/// - sql.connectionString: the value of the Password (or PWD) keyword only, e.g.
///   "Server=.;Database=X;User Id=vbh_sync;Password=dpapi:AQAAANCM...;" becomes Password=&lt;plaintext&gt;.
/// Plain-text secrets still load but produce a warning.
/// </summary>
public static class SyncConfigLoader
{
    public const string SecretPrefix = "dpapi:";
    public const string DefaultFileName = "sync.config.json";

    public static LoadedConfig LoadFile(string path, ISecretProtector protector)
    {
        if (!File.Exists(path)) throw new ConfigException("Config file not found: " + path + " (copy sync.config.example.json to sync.config.json and fill it in)");
        return LoadJson(File.ReadAllText(path), protector);
    }

    public static LoadedConfig LoadJson(string json, ISecretProtector protector)
    {
        SyncConfig? cfg;
        try
        {
            cfg = JsonConvert.DeserializeObject<SyncConfig>(json, new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Ignore });
        }
        catch (JsonException ex)
        {
            // JsonReaderException messages give a line/position, not values.
            throw new ConfigException("Config is not valid JSON: " + ex.Message);
        }
        if (cfg == null) throw new ConfigException("Config is empty");
        cfg.Sql ??= new SyncConfig.SqlSection();
        cfg.Api ??= new SyncConfig.ApiSection();
        cfg.Sync ??= new SyncConfig.SyncSection();
        cfg.Reconcile ??= new SyncConfig.ReconcileSection();
        cfg.Polling ??= new SyncConfig.PollingSection();
        if (string.IsNullOrWhiteSpace(cfg.Mode)) cfg.Mode = SyncModes.Polling;

        var warnings = new List<string>();
        Validate(cfg);
        cfg.Api.ApiKey = ExpandSecret(cfg.Api.ApiKey, protector, "api.apiKey", warnings);
        cfg.Sql.ConnectionString = ExpandConnectionString(cfg.Sql.ConnectionString, protector, warnings);
        return new LoadedConfig(cfg, warnings);
    }

    private static void Validate(SyncConfig cfg)
    {
        cfg.Mode = cfg.Mode.Trim().ToLowerInvariant();
        if (cfg.Mode != SyncModes.Polling && cfg.Mode != SyncModes.Triggers)
            throw new ConfigException("mode must be \"polling\" or \"triggers\" (found \"" + cfg.Mode + "\")");
        if (string.IsNullOrWhiteSpace(cfg.Sql.ConnectionString)) throw new ConfigException("sql.connectionString is required");
        if (string.IsNullOrWhiteSpace(cfg.Sql.InstanceName)) cfg.Sql.InstanceName = "MSSQLSERVER";
        if (string.IsNullOrWhiteSpace(cfg.Api.BaseUrl)) throw new ConfigException("api.baseUrl is required");
        if (!Uri.TryCreate(cfg.Api.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new ConfigException("api.baseUrl must be an absolute http(s) URL");
        if (uri.Scheme == "http" && !uri.IsLoopback)
            throw new ConfigException("api.baseUrl must use https (http is only allowed for localhost testing)");
        if (string.IsNullOrWhiteSpace(cfg.Api.ApiKey)) throw new ConfigException("api.apiKey is required");
        Range(cfg.Api.TimeoutSeconds, 5, 600, "api.timeoutSeconds");
        Range(cfg.Sync.BatchSize, 1, PayloadBuilder.MaxChunkSize, "sync.batchSize");
        Range(cfg.Sync.DebounceSeconds, 0, 300, "sync.debounceSeconds");
        Range(cfg.Sync.DebounceMaxSeconds, 0, 3600, "sync.debounceMaxSeconds");
        if (cfg.Sync.DebounceMaxSeconds < cfg.Sync.DebounceSeconds) cfg.Sync.DebounceMaxSeconds = cfg.Sync.DebounceSeconds;
        Range(cfg.Sync.SafetyPollMinutes, 1, 1440, "sync.safetyPollMinutes");
        Range(cfg.Sync.MaxAttempts, 1, 100, "sync.maxAttempts");
        Range(cfg.Sync.LogReadLimit, 1, 2000, "sync.logReadLimit");
        Range(cfg.Reconcile.MaxEnqueue, 1, 100000, "reconcile.maxEnqueue");
        Range(cfg.Polling.IntervalSeconds, 5, 86400, "polling.intervalSeconds");
        Range(cfg.Polling.FullScanMinutes, 1, 10080, "polling.fullScanMinutes");
        Range(cfg.Polling.MaxPerCycle, 1, 100000, "polling.maxPerCycle");
        if (cfg.Polling.StateFile != null && cfg.Polling.StateFile.Trim().Length > 0 && cfg.Polling.StateFile.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ConfigException("polling.stateFile is not a valid path");
        if (!ReconcileOptions.TryParseTimeOfDay(cfg.Reconcile.TimeOfDay, out _))
            throw new ConfigException("reconcile.timeOfDay must be a 24-hour time such as \"03:00\"");
    }

    private static void Range(int value, int min, int max, string name)
    {
        if (value < min || value > max) throw new ConfigException(name + " must be between " + min + " and " + max);
    }

    public static bool IsProtected(string? value) =>
        value != null && value.StartsWith(SecretPrefix, StringComparison.OrdinalIgnoreCase);

    public static string Wrap(string protectedBase64) => SecretPrefix + protectedBase64;

    internal static string ExpandSecret(string value, ISecretProtector protector, string field, List<string> warnings)
    {
        if (!IsProtected(value))
        {
            warnings.Add(field + " is stored in plain text; protect it with 'VbhSync.exe protect-secret'.");
            return value;
        }
        var payload = value.Substring(SecretPrefix.Length).Trim();
        string plain;
        try
        {
            plain = protector.Unprotect(payload);
        }
        catch (Exception ex) when (!(ex is ConfigException))
        {
            throw new ConfigException(field + " could not be decrypted (" + ex.GetType().Name + "). DPAPI secrets only work on the PC that created them; run 'VbhSync.exe protect-secret' on this PC.");
        }
        if (string.IsNullOrEmpty(plain)) throw new ConfigException(field + " decrypted to an empty value");
        return plain;
    }

    internal static string ExpandConnectionString(string cs, ISecretProtector protector, List<string> warnings)
    {
        DbConnectionStringBuilder b;
        try
        {
            b = new DbConnectionStringBuilder { ConnectionString = cs };
        }
        catch (ArgumentException)
        {
            throw new ConfigException("sql.connectionString is not a valid connection string");
        }

        var hasPassword = false;
        foreach (var key in new[] { "Password", "PWD" })
        {
            if (!b.TryGetValue(key, out var raw) || raw == null) continue;
            hasPassword = true;
            var value = raw.ToString() ?? "";
            b[key] = ExpandSecret(value, protector, "sql.connectionString " + key, warnings);
        }

        var integrated = b.TryGetValue("Integrated Security", out var integ) && integ != null
            && (string.Equals(integ.ToString(), "true", StringComparison.OrdinalIgnoreCase) || string.Equals(integ.ToString(), "sspi", StringComparison.OrdinalIgnoreCase));
        if (!hasPassword && !integrated) warnings.Add("sql.connectionString has no Password and no Integrated Security.");
        if (!b.ContainsKey("Application Name")) b["Application Name"] = "VbhProductSync";
        return b.ConnectionString;
    }
}
