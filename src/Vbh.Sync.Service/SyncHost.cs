using System;
using System.IO;
using Vbh.Sync.Core;
using Vbh.Sync.Data;

namespace Vbh.Sync.Service;

/// <summary>Wires config, logging, SQL, HTTP, engine and loop together.</summary>
internal sealed class SyncHost : IDisposable
{
    public static string LogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VbhSync", "logs");

    private SyncHost(ISyncLog log, SyncConfig config, SqlChangeStore store, BrokerListener listener, HttpSyncApi api, SyncEngine engine, SyncLoop loop)
    {
        Log = log;
        Config = config;
        Store = store;
        Listener = listener;
        Api = api;
        Engine = engine;
        Loop = loop;
    }

    public ISyncLog Log { get; }
    public SyncConfig Config { get; }
    public SqlChangeStore Store { get; }
    public BrokerListener Listener { get; }
    public HttpSyncApi Api { get; }
    public SyncEngine Engine { get; }
    public SyncLoop Loop { get; }

    public static ISyncLog CreateLog(bool console)
    {
        var file = new RollingFileLog(LogDirectory, retainDays: 14);
        var events = new EventLogSink();
        return console ? new CompositeLog(file, events, new ConsoleLog()) : new CompositeLog(file, events);
    }

    public static SyncHost Create(string configPath, bool console, ISyncLog? log = null)
    {
        log ??= CreateLog(console);
        LoadedConfig loaded;
        try
        {
            loaded = SyncConfigLoader.LoadFile(configPath, new DpapiSecretProtector());
        }
        catch (ConfigException ex)
        {
            log.Error("Config error (" + configPath + "): " + ex.Message);
            throw;
        }
        foreach (var w in loaded.Warnings) log.Warn(w);
        var cfg = loaded.Config;
        log.Info("Config loaded from " + configPath + "; website " + cfg.Api.BaseUrl + ", batch " + cfg.Sync.BatchSize
            + "; nightly reconcile " + (cfg.Reconcile.Enabled ? "at " + cfg.Reconcile.TimeOfDay + " (max " + cfg.Reconcile.MaxEnqueue + " products)" : "off") + ".");

        var store = new SqlChangeStore(cfg.Sql.ConnectionString);
        var listener = new BrokerListener(cfg.Sql.ConnectionString, log);
        var api = new HttpSyncApi(cfg.Api.BaseUrl, cfg.Api.ApiKey, TimeSpan.FromSeconds(cfg.Api.TimeoutSeconds));
        var engine = new SyncEngine(store, api, log, cfg.ToEngineOptions());
        var reconcile = new ReconcileScheduler(store, log, SystemClock.Instance, cfg.ToReconcileOptions());
        var loop = new SyncLoop(engine, listener, log, SystemClock.Instance, new Backoff(), cfg.ToLoopOptions(), reconcile);
        return new SyncHost(log, cfg, store, listener, api, engine, loop);
    }

    public void Dispose()
    {
        Listener.Dispose();
        Api.Dispose();
    }
}
