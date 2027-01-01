using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;
using Vbh.Sync.Data;

namespace Vbh.Sync.Service;

/// <summary>Wires config, logging, SQL, HTTP, engine and loop together, for either mode.</summary>
internal sealed class SyncHost : IDisposable
{
    public static string LogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VbhSync", "logs");

    private readonly SqlChangeStore? _store;
    private readonly BrokerListener? _listener;
    private readonly SyncEngine? _engine;
    private readonly SyncLoop? _loop;
    private readonly PollingSyncer? _poller;
    private readonly PollingLoop? _pollLoop;

    private SyncHost(ISyncLog log, SyncConfig config, HttpSyncApi api,
        SqlChangeStore? store, BrokerListener? listener, SyncEngine? engine, SyncLoop? loop,
        PollingSyncer? poller, PollingLoop? pollLoop)
    {
        Log = log;
        Config = config;
        Api = api;
        _store = store;
        _listener = listener;
        _engine = engine;
        _loop = loop;
        _poller = poller;
        _pollLoop = pollLoop;
    }

    public ISyncLog Log { get; }
    public SyncConfig Config { get; }
    public HttpSyncApi Api { get; }
    public bool IsPolling => _poller != null;

    /// <summary>triggers mode only (the change log, reconcile).</summary>
    public SqlChangeStore Store => _store ?? throw new InvalidOperationException("this command needs mode \"triggers\"");
    public SyncEngine Engine => _engine ?? throw new InvalidOperationException("this command needs mode \"triggers\"");
    public SyncLoop Loop => _loop ?? throw new InvalidOperationException("this command needs mode \"triggers\"");
    /// <summary>polling mode only.</summary>
    public PollingSyncer Poller => _poller ?? throw new InvalidOperationException("this command needs mode \"polling\"");

    /// <summary>The service loop of whichever mode is configured.</summary>
    public Task RunLoopAsync(CancellationToken ct) => _pollLoop != null ? _pollLoop.RunAsync(ct) : Loop.RunAsync(ct);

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
        var api = new HttpSyncApi(cfg.Api.BaseUrl, cfg.Api.ApiKey, TimeSpan.FromSeconds(cfg.Api.TimeoutSeconds));

        if (cfg.IsPolling)
        {
            var stateFile = cfg.ResolveStateFile();
            log.Info("Config loaded from " + configPath + "; mode polling (read-only), website " + cfg.Api.BaseUrl + ", batch " + cfg.Sync.BatchSize
                + ", every " + cfg.Polling.IntervalSeconds + " s, full pass every " + cfg.Polling.FullScanMinutes + " min, max " + cfg.Polling.MaxPerCycle
                + " per round; state file " + stateFile + ".");
            var source = new SqlPollingSource(cfg.Sql.ConnectionString);
            var reader = new SqlProductReader(cfg.Sql.ConnectionString);
            var poller = new PollingSyncer(source, reader, new FilePollingStateStore(stateFile), api, log, SystemClock.Instance,
                cfg.ToEngineOptions(), cfg.ToPollingOptions());
            var pollLoop = new PollingLoop(poller, log, SystemClock.Instance, new Backoff(), cfg.ToPollingOptions());
            return new SyncHost(log, cfg, api, null, null, null, null, poller, pollLoop);
        }

        log.Info("Config loaded from " + configPath + "; mode triggers, website " + cfg.Api.BaseUrl + ", batch " + cfg.Sync.BatchSize
            + "; nightly reconcile " + (cfg.Reconcile.Enabled ? "at " + cfg.Reconcile.TimeOfDay + " (max " + cfg.Reconcile.MaxEnqueue + " products)" : "off") + ".");
        var store = new SqlChangeStore(cfg.Sql.ConnectionString);
        var listener = new BrokerListener(cfg.Sql.ConnectionString, log);
        var engine = new SyncEngine(store, api, log, cfg.ToEngineOptions());
        var reconcile = new ReconcileScheduler(store, log, SystemClock.Instance, cfg.ToReconcileOptions());
        var loop = new SyncLoop(engine, listener, log, SystemClock.Instance, new Backoff(), cfg.ToLoopOptions(), reconcile);
        return new SyncHost(log, cfg, api, store, listener, engine, loop, null, null);
    }

    public void Dispose()
    {
        _listener?.Dispose();
        Api.Dispose();
    }
}
