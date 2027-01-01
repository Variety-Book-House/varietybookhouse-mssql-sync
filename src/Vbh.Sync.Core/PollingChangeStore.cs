using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vbh.Sync.Core;

/// <summary>A product that differs from what the website last settled.</summary>
public sealed class PendingProduct
{
    public PendingProduct(long productId, HashValue hash, bool created)
    {
        ProductId = productId;
        Hash = hash;
        Created = created;
    }

    public long ProductId { get; }
    /// <summary>The hash read by the full pass. It is what gets recorded as settled, never anything newer than what was sent.</summary>
    public HashValue Hash { get; }
    /// <summary>True: not in the state yet, sent with the full payload ("created"). False: changed, sent as "updated".</summary>
    public bool Created { get; }
}

/// <summary>
/// Lets the unchanged <see cref="SyncEngine"/> drive the polling mode. The "log" is the list of pending products
/// (LogId = Product_ID, Op I for created and U for updated); "delete the log row" means "record the hash as settled";
/// "move to dead" means "put it on the dead-letter list". So every website answer is handled exactly as in triggers mode
/// (docs/CONTRACT.md) and nothing is ever written to the billing database: the reads go to <see cref="IProductReader"/>,
/// the writes to the in-memory <see cref="PollingState"/>.
/// Each pending product is offered once per instance; a product that was retried is offered again by the next round.
/// </summary>
public sealed class PollingChangeStore : IChangeStore
{
    private readonly IProductReader _reader;
    private readonly PollingState _state;
    private readonly IClock _clock;
    private readonly List<PendingProduct> _pending;
    private readonly Dictionary<long, PendingProduct> _byId;
    private readonly HashSet<long> _settled = new HashSet<long>();
    private readonly HashSet<long> _dead = new HashSet<long>();
    private int _cursor;

    public PollingChangeStore(IProductReader reader, PollingState state, IClock clock, IReadOnlyList<PendingProduct> pending)
    {
        _reader = reader;
        _state = state;
        _clock = clock;
        _pending = pending.ToList();
        _byId = new Dictionary<long, PendingProduct>(_pending.Count);
        foreach (var p in _pending) _byId[p.ProductId] = p;
    }

    /// <summary>Products recorded as settled (answered, or no longer sendable).</summary>
    public int SettledCount => _settled.Count;
    /// <summary>Products put on the dead-letter list.</summary>
    public int DeadCount => _dead.Count;
    /// <summary>Products that got neither: they will be tried again by a later round.</summary>
    public int UnresolvedCount => _pending.Count(p => !_settled.Contains(p.ProductId) && !_dead.Contains(p.ProductId));
    public IReadOnlyList<PendingProduct> Unresolved => _pending.Where(p => !_settled.Contains(p.ProductId) && !_dead.Contains(p.ProductId)).ToList();

    public Task<IReadOnlyList<ChangeEntry>> ReadLogAsync(int limit, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var take = Math.Max(0, Math.Min(limit, _pending.Count - _cursor));
        var list = new List<ChangeEntry>(take);
        for (var i = 0; i < take; i++)
        {
            var p = _pending[_cursor + i];
            _state.Attempts.TryGetValue(p.ProductId, out var attempts);
            list.Add(new ChangeEntry
            {
                LogId = p.ProductId,
                ProductId = p.ProductId,
                Source = ChangeEntry.SourceProduct,
                Op = p.Created ? 'I' : 'U',
                ChangedAt = now,
                Attempts = attempts,
            });
        }
        _cursor += take;
        return Task.FromResult<IReadOnlyList<ChangeEntry>>(list);
    }

    public Task<IReadOnlyList<ProductRow>> LoadProductsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct) =>
        _reader.LoadProductsAsync(productIds, ct);

    public Task<IReadOnlyDictionary<string, long>> LoadMaxProductIdByBarcodeAsync(IReadOnlyCollection<string> barcodes, CancellationToken ct) =>
        _reader.LoadMaxProductIdByBarcodeAsync(barcodes, ct);

    /// <summary>"Delete the log rows": the website answered (or the product cannot be sent at all): record it as settled.</summary>
    public Task DeleteLogAsync(IReadOnlyCollection<long> logIds, CancellationToken ct)
    {
        Settle(logIds);
        return Task.CompletedTask;
    }

    public Task IncrementAttemptsAsync(IReadOnlyCollection<long> logIds, CancellationToken ct)
    {
        foreach (var id in logIds)
        {
            if (!_byId.ContainsKey(id)) continue;
            _state.Attempts.TryGetValue(id, out var n);
            _state.Attempts[id] = n + 1;
        }
        _state.Dirty = true;
        return Task.CompletedTask;
    }

    public Task MoveToDeadAsync(IReadOnlyCollection<long> logIds, string reason, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        foreach (var id in logIds)
        {
            if (!_byId.TryGetValue(id, out var p)) continue;
            _state.Dead[id] = new DeadLetter(id, p.Hash, now, reason);
            _state.Attempts.Remove(id);
            _dead.Add(id);
        }
        _state.Dirty = true;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Called for products whose answer settled them, after the log rows were deleted (the same set, plus 'invalid'
    /// which was also dead-lettered). Settling is idempotent.
    /// </summary>
    public Task MarkSyncedAsync(IReadOnlyCollection<long> productIds, CancellationToken ct)
    {
        Settle(productIds);
        return Task.CompletedTask;
    }

    private void Settle(IEnumerable<long> ids)
    {
        foreach (var id in ids)
        {
            if (!_byId.TryGetValue(id, out var p)) continue;
            _state.Settled[id] = p.Hash;
            _state.Attempts.Remove(id);
            // An answered product stops being a dead letter, except one dead-lettered in this very round:
            // that is 'invalid' (the engine dead-letters it first and then settles it, so it is not re-sent
            // until the product changes).
            if (!_dead.Contains(id)) _state.Dead.Remove(id);
            _settled.Add(id);
        }
        _state.Dirty = true;
    }
}
