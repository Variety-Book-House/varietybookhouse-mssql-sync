using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Vbh.Sync.Core;

/// <summary>A 20 byte SHA1 (HASHBYTES('SHA1', ...)) kept as three fields so 100 000 of them need no arrays.</summary>
public readonly struct HashValue : IEquatable<HashValue>
{
    public const int Size = 20;
    private readonly ulong _a;
    private readonly ulong _b;
    private readonly uint _c;

    private HashValue(ulong a, ulong b, uint c)
    {
        _a = a;
        _b = b;
        _c = c;
    }

    public static HashValue FromBytes(byte[] bytes, int offset = 0)
    {
        if (bytes == null || bytes.Length - offset < Size) throw new ArgumentException("a SHA1 hash is " + Size + " bytes", nameof(bytes));
        return new HashValue(ReadU64(bytes, offset), ReadU64(bytes, offset + 8), (uint)(bytes[offset + 16] << 24 | bytes[offset + 17] << 16 | bytes[offset + 18] << 8 | bytes[offset + 19]));
    }

    public byte[] ToBytes()
    {
        var b = new byte[Size];
        WriteU64(b, 0, _a);
        WriteU64(b, 8, _b);
        b[16] = (byte)(_c >> 24);
        b[17] = (byte)(_c >> 16);
        b[18] = (byte)(_c >> 8);
        b[19] = (byte)_c;
        return b;
    }

    private static ulong ReadU64(byte[] b, int o)
    {
        ulong v = 0;
        for (var i = 0; i < 8; i++) v = (v << 8) | b[o + i];
        return v;
    }

    private static void WriteU64(byte[] b, int o, ulong v)
    {
        for (var i = 7; i >= 0; i--)
        {
            b[o + i] = (byte)v;
            v >>= 8;
        }
    }

    public bool Equals(HashValue other) => _a == other._a && _b == other._b && _c == other._c;
    public override bool Equals(object? obj) => obj is HashValue h && Equals(h);
    public override int GetHashCode() => unchecked((int)(_a ^ (_a >> 32) ^ _b ^ (_b >> 32) ^ _c));
    public static bool operator ==(HashValue x, HashValue y) => x.Equals(y);
    public static bool operator !=(HashValue x, HashValue y) => !x.Equals(y);

    public override string ToString()
    {
        var sb = new StringBuilder(Size * 2);
        foreach (var x in ToBytes()) sb.Append(x.ToString("x2"));
        return sb.ToString();
    }
}

/// <summary>A product the website did not take (see docs/CONTRACT.md): the polling equivalent of a VBH_Change_Dead row.</summary>
public sealed class DeadLetter
{
    public DeadLetter(long productId, HashValue hash, DateTime atUtc, string reason)
    {
        ProductId = productId;
        Hash = hash;
        AtUtc = atUtc;
        Reason = reason;
    }

    public long ProductId { get; }
    /// <summary>The product's hash when it failed. While the product still has this hash it is not retried (until <see cref="PollingOptions.DeadRetryAfter"/>).</summary>
    public HashValue Hash { get; }
    public DateTime AtUtc { get; }
    public string Reason { get; }
}

/// <summary>Everything the polling mode remembers between runs. Held in memory; see <see cref="FilePollingStateStore"/> for the file.</summary>
public sealed class PollingState
{
    public const string KindBaseline = "baseline";
    public const string KindCatchup = "catchup";

    /// <summary>When a baseline (or a complete catchup) was recorded. Null = none: nothing may be sent.</summary>
    public DateTime? BaselineAtUtc { get; set; }
    /// <summary><see cref="KindBaseline"/> or <see cref="KindCatchup"/>.</summary>
    public string? BaselineKind { get; set; }
    /// <summary>Set while a catchup is unfinished (no baseline yet); lets the next catchup skip what was already sent.</summary>
    public DateTime? CatchupStartedAtUtc { get; set; }
    public DateTime? LastFullScanAtUtc { get; set; }
    /// <summary>The change probe of the last round that left nothing behind; null forces a full pass.</summary>
    public long? LastProbe { get; set; }

    /// <summary>Product_ID -> hash of the state the website has settled.</summary>
    public Dictionary<long, HashValue> Settled { get; } = new Dictionary<long, HashValue>();
    /// <summary>Product_ID -> website "error" answers so far (only products still being retried).</summary>
    public Dictionary<long, int> Attempts { get; } = new Dictionary<long, int>();
    public Dictionary<long, DeadLetter> Dead { get; } = new Dictionary<long, DeadLetter>();

    public bool Dirty { get; set; }
    public bool HasBaseline => BaselineAtUtc.HasValue;
}

public sealed class StateCorruptException : Exception
{
    public StateCorruptException(string message) : base(message) { }
}

/// <summary>
/// Compact binary layout (big enough for 100 000+ products in about 3 MB):
/// "VBHPOLL1", int32 version, header fields, three tables, then a SHA-256 of everything before it.
/// A torn or edited file fails the digest and is reported as corrupt instead of being trusted.
/// </summary>
public static class PollingStateFormat
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("VBHPOLL1");
    private const int Version = 1;
    private const int DigestSize = 32;

    public static byte[] Serialize(PollingState s)
    {
        using (var ms = new MemoryStream(64 + s.Settled.Count * (8 + HashValue.Size) + s.Dead.Count * 200))
        {
            var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(Magic);
            w.Write(Version);
            WriteTime(w, s.BaselineAtUtc);
            w.Write(s.BaselineKind ?? "");
            WriteTime(w, s.CatchupStartedAtUtc);
            WriteTime(w, s.LastFullScanAtUtc);
            w.Write(s.LastProbe.HasValue);
            w.Write(s.LastProbe ?? 0L);

            w.Write(s.Settled.Count);
            foreach (var kv in s.Settled)
            {
                w.Write(kv.Key);
                w.Write(kv.Value.ToBytes());
            }
            w.Write(s.Attempts.Count);
            foreach (var kv in s.Attempts)
            {
                w.Write(kv.Key);
                w.Write(kv.Value);
            }
            w.Write(s.Dead.Count);
            foreach (var d in s.Dead.Values)
            {
                w.Write(d.ProductId);
                w.Write(d.Hash.ToBytes());
                WriteTime(w, d.AtUtc);
                w.Write(d.Reason);
            }
            w.Flush();
            var body = ms.ToArray();
            using (var sha = SHA256.Create())
            {
                var digest = sha.ComputeHash(body);
                var all = new byte[body.Length + DigestSize];
                Buffer.BlockCopy(body, 0, all, 0, body.Length);
                Buffer.BlockCopy(digest, 0, all, body.Length, DigestSize);
                return all;
            }
        }
    }

    public static PollingState Deserialize(byte[] data)
    {
        if (data.Length < Magic.Length + 4 + DigestSize) throw new StateCorruptException("the file is too short");
        var bodyLength = data.Length - DigestSize;
        using (var sha = SHA256.Create())
        {
            var digest = sha.ComputeHash(data, 0, bodyLength);
            for (var i = 0; i < DigestSize; i++)
                if (digest[i] != data[bodyLength + i]) throw new StateCorruptException("the checksum does not match (the file is damaged or was edited)");
        }
        try
        {
            using (var ms = new MemoryStream(data, 0, bodyLength, false))
            {
                var r = new BinaryReader(ms, Encoding.UTF8);
                var magic = r.ReadBytes(Magic.Length);
                for (var i = 0; i < Magic.Length; i++)
                    if (magic.Length != Magic.Length || magic[i] != Magic[i]) throw new StateCorruptException("this is not a VbhSync state file");
                var version = r.ReadInt32();
                if (version != Version) throw new StateCorruptException("unsupported state file version " + version);

                var s = new PollingState
                {
                    BaselineAtUtc = ReadTime(r),
                    BaselineKind = NullIfEmpty(r.ReadString()),
                    CatchupStartedAtUtc = ReadTime(r),
                    LastFullScanAtUtc = ReadTime(r),
                };
                var hasProbe = r.ReadBoolean();
                var probe = r.ReadInt64();
                s.LastProbe = hasProbe ? probe : (long?)null;

                var n = ReadCount(r, bodyLength, 8 + HashValue.Size);
                for (var i = 0; i < n; i++)
                {
                    var id = r.ReadInt64();
                    s.Settled[id] = HashValue.FromBytes(r.ReadBytes(HashValue.Size));
                }
                n = ReadCount(r, bodyLength, 12);
                for (var i = 0; i < n; i++) s.Attempts[r.ReadInt64()] = r.ReadInt32();
                n = ReadCount(r, bodyLength, 8 + HashValue.Size + 8 + 1);
                for (var i = 0; i < n; i++)
                {
                    var id = r.ReadInt64();
                    var hash = HashValue.FromBytes(r.ReadBytes(HashValue.Size));
                    var at = ReadTime(r) ?? DateTime.UtcNow;
                    var reason = r.ReadString();
                    s.Dead[id] = new DeadLetter(id, hash, at, reason);
                }
                if (ms.Position != ms.Length) throw new StateCorruptException("unexpected data at the end of the file");
                return s;
            }
        }
        catch (EndOfStreamException)
        {
            throw new StateCorruptException("the file ends early");
        }
        catch (ArgumentException ex)
        {
            throw new StateCorruptException("the file content is invalid (" + ex.GetType().Name + ")");
        }
        catch (FormatException ex)
        {
            throw new StateCorruptException("the file content is invalid (" + ex.GetType().Name + ")");
        }
    }

    private static int ReadCount(BinaryReader r, int bodyLength, int minBytesPerEntry)
    {
        var n = r.ReadInt32();
        if (n < 0 || (long)n * minBytesPerEntry > bodyLength) throw new StateCorruptException("an entry count is out of range");
        return n;
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    private static void WriteTime(BinaryWriter w, DateTime? t) => w.Write(t.HasValue ? t.Value.ToUniversalTime().Ticks : 0L);

    private static DateTime? ReadTime(BinaryReader r)
    {
        var ticks = r.ReadInt64();
        if (ticks == 0) return null;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) throw new StateCorruptException("a time value is out of range");
        return new DateTime(ticks, DateTimeKind.Utc);
    }
}
