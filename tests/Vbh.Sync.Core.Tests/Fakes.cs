using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vbh.Sync.Core;

namespace Vbh.Sync.Core.Tests;

internal sealed class FakeStore : IChangeStore
{
    private long _nextLogId = 1;
    public List<ChangeEntry> Log { get; } = new List<ChangeEntry>();
    public List<(ChangeEntry Entry, string Reason, int Attempts)> Dead { get; } = new List<(ChangeEntry, string, int)>();
    public Dictionary<long, ProductRow> Products { get; } = new Dictionary<long, ProductRow>();
    public int Writes { get; private set; }
    /// <summary>Runs after the log is read, i.e. while the cycle is in flight.</summary>
    public Action? AfterRead { get; set; }

    public ChangeEntry Add(long productId, char source, char op, int attempts = 0)
    {
        var e = new ChangeEntry { LogId = _nextLogId++, ProductId = productId, Source = source, Op = op, ChangedAt = DateTime.Now, Attempts = attempts };
        Log.Add(e);
        return e;
    }

    public ProductRow Product(long id, string barcode, string? qty = "5", string? title = "BOOK " + "X", decimal? mrp = 199m,
        string? author = "Ruskin Bond", string? publisher = "Rupa", string? subject = "Fiction")
    {
        var r = new ProductRow { ProductId = id, Barcode = barcode, Qty = qty, Title = title, Mrp = mrp, Author = author, Publisher = publisher, Subject = subject };
        Products[id] = r;
        return r;
    }

    public Task<IReadOnlyList<ChangeEntry>> ReadLogAsync(int limit, CancellationToken ct)
    {
        IReadOnlyList<ChangeEntry> list = Log.OrderBy(e => e.LogId).Take(limit)
            .Select(e => new ChangeEntry { LogId = e.LogId, ProductId = e.ProductId, Source = e.Source, Op = e.Op, ChangedAt = e.ChangedAt, Attempts = e.Attempts })
            .ToList();
        AfterRead?.Invoke();
        return Task.FromResult(list);
    }

    public Task<IReadOnlyList<ProductRow>> LoadProductsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct)
    {
        IReadOnlyList<ProductRow> rows = productIds.Where(Products.ContainsKey).Select(id => Products[id]).ToList();
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyDictionary<string, long>> LoadMaxProductIdByBarcodeAsync(IReadOnlyCollection<string> barcodes, CancellationToken ct)
    {
        var set = new HashSet<string>(barcodes, StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, long> map = Products.Values
            .Where(p => p.Barcode != null && set.Contains(p.Barcode.Trim()))
            .GroupBy(p => p.Barcode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(p => p.ProductId), StringComparer.OrdinalIgnoreCase);
        return Task.FromResult(map);
    }

    public Task DeleteLogAsync(IReadOnlyCollection<long> logIds, CancellationToken ct)
    {
        Writes++;
        Log.RemoveAll(e => logIds.Contains(e.LogId));
        return Task.CompletedTask;
    }

    public Task IncrementAttemptsAsync(IReadOnlyCollection<long> logIds, CancellationToken ct)
    {
        Writes++;
        foreach (var e in Log.Where(e => logIds.Contains(e.LogId))) e.Attempts++;
        return Task.CompletedTask;
    }

    /// <summary>Product ids passed to MarkSyncedAsync, one list per call.</summary>
    public List<List<long>> Marked { get; } = new List<List<long>>();
    public Exception? MarkFailure { get; set; }
    public IEnumerable<long> MarkedIds => Marked.SelectMany(m => m);

    public Task MarkSyncedAsync(IReadOnlyCollection<long> productIds, CancellationToken ct)
    {
        Marked.Add(productIds.ToList());
        if (MarkFailure != null) throw MarkFailure;
        return Task.CompletedTask;
    }

    public Task MoveToDeadAsync(IReadOnlyCollection<long> logIds, string reason, CancellationToken ct)
    {
        Writes++;
        foreach (var e in Log.Where(e => logIds.Contains(e.LogId)).ToList())
        {
            Dead.Add((e, reason, e.Attempts + 1));
            Log.Remove(e);
        }
        return Task.CompletedTask;
    }
}

internal sealed class FakeApi : ISyncApi
{
    public List<(List<SyncItem> Items, bool DryRun)> Calls { get; } = new List<(List<SyncItem>, bool)>();
    /// <summary>Per-call override of the whole response.</summary>
    public Queue<SyncApiResponse> Responses { get; } = new Queue<SyncApiResponse>();
    /// <summary>Per-item status when no override is queued.</summary>
    public Func<SyncItem, (string Status, string? Reason)> StatusFor { get; set; } = _ => (SyncStatuses.Updated, null);

    public Task<SyncApiResponse> PostAsync(IReadOnlyList<SyncItem> items, bool dryRun, CancellationToken ct)
    {
        Calls.Add((items.ToList(), dryRun));
        if (Responses.Count > 0) return Task.FromResult(Responses.Dequeue());
        var results = items.Select(i =>
        {
            var (s, r) = StatusFor(i);
            return new SyncResultDto { MssqlProductId = i.MssqlProductId, Status = s, Reason = r };
        }).ToList();
        return Task.FromResult(new SyncApiResponse { Outcome = ApiOutcome.Ok, HttpStatus = 200, Results = results });
    }
}

internal sealed class ListLog : ISyncLog
{
    public List<string> Lines { get; } = new List<string>();
    public void Info(string message) => Add("INFO " + message);
    public void Warn(string message, Exception? ex = null) => Add("WARN " + message + (ex == null ? "" : " | " + ex.Message));
    public void Error(string message, Exception? ex = null) => Add("ERROR " + message + (ex == null ? "" : " | " + ex.Message));
    private void Add(string s) { lock (Lines) Lines.Add(s); }
}

internal sealed class FakeClock : IClock
{
    public DateTime UtcNow { get; set; } = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public List<TimeSpan> Delays { get; } = new List<TimeSpan>();
    public Action<TimeSpan>? OnDelay { get; set; }

    public Task Delay(TimeSpan delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Delays.Add(delay);
        UtcNow += delay;
        OnDelay?.Invoke(delay);
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}

internal sealed class ReverseProtector : ISecretProtector
{
    public string Protect(string plaintext) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new string(plaintext.Reverse().ToArray())));
    public string Unprotect(string protectedBase64) => new string(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedBase64)).Reverse().ToArray());
}

internal sealed class FakeReconcileStore : IReconcileStore
{
    public ReconcileState State { get; set; } = new ReconcileState();
    public Func<ReconcileResult> OnReconcile { get; set; } = () => new ReconcileResult { Enqueued = 0 };
    public Exception? StateFailure { get; set; }
    public Exception? ReconcileFailure { get; set; }
    public int StateReads, Reconciles, Baselines;
    public List<int> MaxEnqueues { get; } = new List<int>();

    public Task<ReconcileState> GetStateAsync(CancellationToken ct)
    {
        StateReads++;
        if (StateFailure != null) throw StateFailure;
        return Task.FromResult(State);
    }

    public Task<ReconcileResult> ReconcileAsync(int maxEnqueue, bool dryRun, CancellationToken ct)
    {
        Reconciles++;
        MaxEnqueues.Add(maxEnqueue);
        if (ReconcileFailure != null) throw ReconcileFailure;
        return Task.FromResult(OnReconcile());
    }

    public Task<ReconcileResult> BaselineAsync(bool dryRun, bool force, CancellationToken ct)
    {
        Baselines++;
        return Task.FromResult(new ReconcileResult { Mode = "baseline" });
    }
}

/// <summary>The read-only database of polling mode: a probe number and a Product_ID -> hash table the test edits.</summary>
internal sealed class FakePollingSource : IPollingSource
{
    public long Probe { get; set; } = 1;
    public Dictionary<long, HashValue> Hashes { get; } = new Dictionary<long, HashValue>();
    public int ProbeCalls { get; private set; }
    public int HashCalls { get; private set; }
    public Exception? ProbeFailure { get; set; }

    /// <summary>Like a billing edit: changes the product's hash and the probe.</summary>
    public void Set(long id, int version)
    {
        Hashes[id] = H(id, version);
        Probe++;
    }

    public void Remove(long id)
    {
        Hashes.Remove(id);
        Probe++;
    }

    public static HashValue H(long id, int version)
    {
        var b = new byte[HashValue.Size];
        BitConverter.GetBytes(id).CopyTo(b, 0);
        BitConverter.GetBytes(version).CopyTo(b, 8);
        b[19] = 7;
        return HashValue.FromBytes(b);
    }

    public Task<long> ReadProbeAsync(CancellationToken ct)
    {
        ProbeCalls++;
        if (ProbeFailure != null) throw ProbeFailure;
        return Task.FromResult(Probe);
    }

    public Task<Dictionary<long, HashValue>> ReadHashesAsync(CancellationToken ct)
    {
        HashCalls++;
        return Task.FromResult(new Dictionary<long, HashValue>(Hashes));
    }
}

/// <summary>Keeps the state as bytes, exactly like the file does, so every save/load also tests the serialiser.</summary>
internal sealed class MemoryStateStore : IPollingStateStore
{
    public byte[]? Bytes { get; set; }
    public int Saves { get; private set; }
    public int Loads { get; private set; }
    public bool Locked { get; set; }
    public string Location => "memory";

    public PollingStateLoad Load()
    {
        Loads++;
        if (Bytes == null) return new PollingStateLoad(new PollingState(), StateLoadStatus.Missing, "There is no state file at memory.");
        return new PollingStateLoad(PollingStateFormat.Deserialize(Bytes), StateLoadStatus.Loaded, null);
    }

    public void Save(PollingState state)
    {
        Saves++;
        Bytes = PollingStateFormat.Serialize(state);
        state.Dirty = false;
    }

    public IDisposable AcquireLock()
    {
        if (Locked) throw new StateLockedException("locked");
        Locked = true;
        return new Release(this);
    }

    private sealed class Release : IDisposable
    {
        private readonly MemoryStateStore _s;
        public Release(MemoryStateStore s) { _s = s; }
        public void Dispose() => _s.Locked = false;
    }
}
