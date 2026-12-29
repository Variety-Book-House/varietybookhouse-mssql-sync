using System;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;

namespace Vbh.Sync.Service;

internal sealed class VbhSyncService : ServiceBase
{
    public const string Name = "VbhProductSync";
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    private readonly string _configPath;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private SyncHost? _host;
    private ISyncLog _log = new EventLogSink();

    public VbhSyncService(string configPath)
    {
        _configPath = configPath;
        ServiceName = Name;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        _log = SyncHost.CreateLog(console: false);
        _log.Info("Service starting.");
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        // Never block OnStart (SCM gives 30 s); config/SQL problems are retried in the background.
        _worker = Task.Run(() => RunAsync(ct));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = new Backoff();
        while (!ct.IsCancellationRequested && _host == null)
        {
            try
            {
                _host = SyncHost.Create(_configPath, console: false, log: _log);
            }
            catch (Exception ex)
            {
                // ConfigException is already logged by SyncHost.Create.
                if (!(ex is ConfigException)) _log.Error("Could not start the sync host.", ex);
                try { await Task.Delay(backoff.Next(), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        if (_host == null) return;
        try
        {
            await _host.Loop.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // SyncLoop catches everything itself; this is only a last resort.
            _log.Error("Sync loop ended unexpectedly.", ex);
        }
    }

    protected override void OnStop() => StopWorker();

    protected override void OnShutdown() => StopWorker();

    private void StopWorker()
    {
        _log.Info("Service stopping.");
        try
        {
            RequestAdditionalTime((int)StopTimeout.TotalMilliseconds);
        }
        catch (InvalidOperationException)
        {
        }
        try
        {
            _cts?.Cancel();
            if (_worker != null && !_worker.Wait(StopTimeout))
                _log.Warn("Sync loop did not stop within " + StopTimeout.TotalSeconds + " s; exiting anyway.");
        }
        catch (AggregateException ex)
        {
            _log.Warn("Error while stopping.", ex.InnerException ?? ex);
        }
        finally
        {
            _host?.Dispose();
            _host = null;
            _log.Info("Service stopped.");
        }
    }
}
