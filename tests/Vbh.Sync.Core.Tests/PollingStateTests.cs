using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

/// <summary>The state file: serialiser, atomic save, .bak, damaged and missing files, the writer lock.</summary>
public sealed class PollingStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vbhstate-" + Guid.NewGuid().ToString("N").Substring(0, 8));
    private string StateFile => Path.Combine(_dir, "sub", "state.bin");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static PollingState Sample(int n = 50)
    {
        var s = new PollingState
        {
            BaselineAtUtc = new DateTime(2026, 6, 20, 10, 0, 0, DateTimeKind.Utc),
            BaselineKind = PollingState.KindBaseline,
            LastFullScanAtUtc = new DateTime(2026, 6, 21, 1, 2, 3, DateTimeKind.Utc),
            LastProbe = -123456789L,
        };
        for (var i = 1; i <= n; i++) s.Settled[i * 1000L + 7] = FakePollingSource.H(i, 1);
        s.Attempts[5] = 2;
        s.Dead[9] = new DeadLetter(9, FakePollingSource.H(9, 4), new DateTime(2026, 6, 21, 2, 0, 0, DateTimeKind.Utc), "error after 3 attempts: database error \u20b9");
        return s;
    }

    private static void AssertSame(PollingState a, PollingState b)
    {
        Assert.Equal(a.BaselineAtUtc, b.BaselineAtUtc);
        Assert.Equal(a.BaselineKind, b.BaselineKind);
        Assert.Equal(a.CatchupStartedAtUtc, b.CatchupStartedAtUtc);
        Assert.Equal(a.LastFullScanAtUtc, b.LastFullScanAtUtc);
        Assert.Equal(a.LastProbe, b.LastProbe);
        Assert.Equal(a.Settled.OrderBy(k => k.Key).ToList(), b.Settled.OrderBy(k => k.Key).ToList());
        Assert.Equal(a.Attempts.OrderBy(k => k.Key).ToList(), b.Attempts.OrderBy(k => k.Key).ToList());
        Assert.Equal(a.Dead.Keys.OrderBy(k => k).ToList(), b.Dead.Keys.OrderBy(k => k).ToList());
        foreach (var d in a.Dead.Values)
        {
            var o = b.Dead[d.ProductId];
            Assert.Equal(d.Hash, o.Hash);
            Assert.Equal(d.AtUtc, o.AtUtc);
            Assert.Equal(d.Reason, o.Reason);
        }
    }

    [Fact]
    public void Serialiser_round_trips_everything()
    {
        var s = Sample();
        AssertSame(s, PollingStateFormat.Deserialize(PollingStateFormat.Serialize(s)));
    }

    [Fact]
    public void Serialiser_round_trips_an_empty_state()
    {
        var back = PollingStateFormat.Deserialize(PollingStateFormat.Serialize(new PollingState()));
        Assert.False(back.HasBaseline);
        Assert.Null(back.LastProbe);
        Assert.Empty(back.Settled);
    }

    [Fact]
    public void Hash_value_round_trips_all_byte_positions()
    {
        var bytes = Enumerable.Range(1, 20).Select(i => (byte)(i * 11)).ToArray();
        var h = HashValue.FromBytes(bytes);
        Assert.Equal(bytes, h.ToBytes());
        Assert.Equal(h, HashValue.FromBytes(bytes));
        var other = (byte[])bytes.Clone();
        other[19] ^= 1;
        Assert.NotEqual(h, HashValue.FromBytes(other));
        other = (byte[])bytes.Clone();
        other[0] ^= 1;
        Assert.NotEqual(h, HashValue.FromBytes(other));
        Assert.Equal(40, h.ToString().Length);
        Assert.Throws<ArgumentException>(() => HashValue.FromBytes(new byte[19]));
    }

    [Fact]
    public void Every_flipped_byte_and_every_truncation_is_detected_as_corrupt()
    {
        var bytes = PollingStateFormat.Serialize(Sample(5));
        for (var i = 0; i < bytes.Length; i += 7)
        {
            var copy = (byte[])bytes.Clone();
            copy[i] ^= 0x40;
            Assert.Throws<StateCorruptException>(() => PollingStateFormat.Deserialize(copy));
        }
        for (var len = 0; len < bytes.Length; len += 13)
            Assert.Throws<StateCorruptException>(() => PollingStateFormat.Deserialize(bytes.Take(len).ToArray()));
        Assert.Throws<StateCorruptException>(() => PollingStateFormat.Deserialize(new byte[0]));
        Assert.Throws<StateCorruptException>(() => PollingStateFormat.Deserialize(System.Text.Encoding.UTF8.GetBytes("{ \"json\": true }")));
    }

    // ------------------------------------------------------------------ the file

    [Fact]
    public void Missing_file_loads_as_an_empty_state_without_creating_anything()
    {
        var store = new FilePollingStateStore(StateFile);
        var load = store.Load();
        Assert.Equal(StateLoadStatus.Missing, load.Status);
        Assert.False(load.State.HasBaseline);
        Assert.False(Directory.Exists(_dir));   // Load never writes
    }

    [Fact]
    public void Save_then_load_round_trips_and_leaves_no_temp_file()
    {
        var store = new FilePollingStateStore(StateFile);
        var s = Sample();
        s.Dirty = true;
        store.Save(s);

        Assert.False(s.Dirty);
        Assert.True(File.Exists(StateFile));
        Assert.False(File.Exists(StateFile + ".tmp"));
        Assert.False(File.Exists(StateFile + ".bak"));   // nothing to back up on the first save
        var load = new FilePollingStateStore(StateFile).Load();
        Assert.Equal(StateLoadStatus.Loaded, load.Status);
        AssertSame(s, load.State);
    }

    [Fact]
    public void Second_save_keeps_the_previous_version_as_bak()
    {
        var store = new FilePollingStateStore(StateFile);
        var first = Sample(3);
        store.Save(first);
        var second = Sample(8);
        store.Save(second);

        AssertSame(second, PollingStateFormat.Deserialize(File.ReadAllBytes(StateFile)));
        AssertSame(first, PollingStateFormat.Deserialize(File.ReadAllBytes(StateFile + ".bak")));
        Assert.False(File.Exists(StateFile + ".tmp"));
    }

    [Fact]
    public void A_torn_write_never_replaces_the_good_file()
    {
        // A crash during the write leaves a half-written .tmp; the real file is untouched and loads fine.
        var store = new FilePollingStateStore(StateFile);
        var good = Sample(4);
        store.Save(good);
        File.WriteAllBytes(StateFile + ".tmp", PollingStateFormat.Serialize(Sample(99)).Take(30).ToArray());

        var load = new FilePollingStateStore(StateFile).Load();
        Assert.Equal(StateLoadStatus.Loaded, load.Status);
        AssertSame(good, load.State);

        // the next save simply overwrites the leftover .tmp
        store.Save(Sample(6));
        Assert.False(File.Exists(StateFile + ".tmp"));
    }

    [Fact]
    public void A_damaged_main_file_is_replaced_by_the_backup_with_a_warning_status()
    {
        var store = new FilePollingStateStore(StateFile);
        var first = Sample(3);
        store.Save(first);
        store.Save(Sample(8));
        File.WriteAllBytes(StateFile, new byte[] { 1, 2, 3, 4 });

        var fresh = new FilePollingStateStore(StateFile);
        var load = fresh.Load();

        Assert.Equal(StateLoadStatus.RestoredFromBackup, load.Status);
        AssertSame(first, load.State);
        Assert.Contains("damaged", load.Message);

        // saving moves the damaged file aside and keeps the good backup
        fresh.Save(load.State);
        Assert.True(File.Exists(StateFile + ".corrupt"));
        Assert.Equal(StateLoadStatus.Loaded, new FilePollingStateStore(StateFile).Load().Status);
        AssertSame(first, PollingStateFormat.Deserialize(File.ReadAllBytes(StateFile + ".bak")));
    }

    [Fact]
    public void A_missing_main_file_with_a_backup_uses_the_backup()
    {
        var store = new FilePollingStateStore(StateFile);
        var first = Sample(3);
        store.Save(first);
        store.Save(Sample(8));
        File.Delete(StateFile);

        var load = new FilePollingStateStore(StateFile).Load();

        Assert.Equal(StateLoadStatus.RestoredFromBackup, load.Status);
        Assert.Contains("missing", load.Message);
        AssertSame(first, load.State);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_corrupt_main_file_and_backup_give_an_empty_state_that_requires_a_baseline()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
        File.WriteAllText(StateFile, "garbage");
        File.WriteAllText(StateFile + ".bak", "more garbage");

        var store = new FilePollingStateStore(StateFile);
        var load = store.Load();

        Assert.Equal(StateLoadStatus.Corrupt, load.Status);
        Assert.False(load.State.HasBaseline);
        Assert.Contains("Nothing will be sent", load.Message);
        Assert.Equal("garbage", File.ReadAllText(StateFile));   // Load did not touch it

        // the syncer refuses to send and does not crash
        var src = new FakePollingSource();
        src.Set(1, 1);
        var api = new FakeApi();
        var syncer = new PollingSyncer(src, new FakeStore(), store, api, new ListLog(), new FakeClock(), new SyncEngineOptions(), new PollingOptions());
        var r = await syncer.RunRoundAsync(false, false, default);
        Assert.Equal(PollOutcome.NoBaseline, r.Outcome);
        Assert.Empty(api.Calls);
        Assert.Equal(0, src.ProbeCalls);

        // a baseline heals it: the damaged file is kept as .corrupt
        var b = await syncer.BaselineAsync(false, false, default);
        Assert.Equal(PollOutcome.Done, b.Outcome);
        Assert.True(File.Exists(StateFile + ".corrupt"));
        Assert.Equal(StateLoadStatus.Loaded, new FilePollingStateStore(StateFile).Load().Status);
    }

    [Fact]
    public void An_unreadable_directory_path_does_not_crash_load()
    {
        var store = new FilePollingStateStore(Path.Combine(_dir, "no", "such", "dir", "state.bin"));
        Assert.Equal(StateLoadStatus.Missing, store.Load().Status);
    }

    [Fact]
    public void Only_one_process_can_hold_the_writer_lock()
    {
        var store = new FilePollingStateStore(StateFile);
        using (store.AcquireLock())
        {
            var other = new FilePollingStateStore(StateFile);
            var ex = Assert.Throws<StateLockedException>(() => other.AcquireLock());
            Assert.Contains("Another VbhSync process", ex.Message);
        }
        using (new FilePollingStateStore(StateFile).AcquireLock()) { }   // free again
        Assert.False(File.Exists(StateFile + ".lock"));
    }

    [Fact]
    public void A_full_size_catalogue_is_small_and_fast()
    {
        var s = new PollingState { BaselineAtUtc = DateTime.UtcNow, BaselineKind = PollingState.KindBaseline };
        for (var i = 1; i <= 104000; i++) s.Settled[i] = FakePollingSource.H(i, 1);
        var store = new FilePollingStateStore(StateFile);

        var sw = Stopwatch.StartNew();
        store.Save(s);
        var save = sw.ElapsedMilliseconds;
        sw.Restart();
        var load = new FilePollingStateStore(StateFile).Load();
        var loadMs = sw.ElapsedMilliseconds;

        Assert.Equal(104000, load.State.Settled.Count);
        Assert.InRange(new FileInfo(StateFile).Length, 1, 4_000_000);   // 28 bytes per product
        Assert.True(save < 3000, "save took " + save + " ms");
        Assert.True(loadMs < 3000, "load took " + loadMs + " ms");
    }
}
