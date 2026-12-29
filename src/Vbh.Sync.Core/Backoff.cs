using System;

namespace Vbh.Sync.Core;

/// <summary>Exponential backoff: 5 s, 10 s, 20 s ... capped at 5 min, with +/-20% jitter. Reset after a success.</summary>
public sealed class Backoff
{
    private readonly TimeSpan _initial;
    private readonly TimeSpan _max;
    private readonly double _jitter;
    private readonly Func<double> _random;
    private int _failures;

    public Backoff() : this(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5)) { }

    public Backoff(TimeSpan initial, TimeSpan max, double jitter = 0.2, Func<double>? random = null)
    {
        if (initial <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(initial));
        if (max < initial) throw new ArgumentOutOfRangeException(nameof(max));
        if (jitter < 0 || jitter >= 1) throw new ArgumentOutOfRangeException(nameof(jitter));
        _initial = initial;
        _max = max;
        _jitter = jitter;
        if (random == null)
        {
            var rng = new Random();
            random = () => { lock (rng) return rng.NextDouble(); };
        }
        _random = random;
    }

    public int Failures => _failures;

    /// <summary>Delay before the next retry; each call counts one more failure.</summary>
    public TimeSpan Next()
    {
        var exp = Math.Min(_failures, 30);
        _failures++;
        var baseMs = Math.Min(_max.TotalMilliseconds, _initial.TotalMilliseconds * Math.Pow(2, exp));
        var factor = 1 + _jitter * (2 * _random() - 1); // [1-j, 1+j)
        var ms = Math.Min(_max.TotalMilliseconds, Math.Max(_initial.TotalMilliseconds * (1 - _jitter), baseMs * factor));
        return TimeSpan.FromMilliseconds(ms);
    }

    public void Reset() => _failures = 0;
}
