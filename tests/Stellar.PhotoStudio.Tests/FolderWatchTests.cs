using System;
using System.Collections.Generic;
using System.IO;
using Stellar.PhotoStudio;
using Stellar.PhotoStudio.Songs;
using Xunit;

namespace Stellar.PhotoStudio.Tests;

public sealed class FolderWatchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ps-watch-" + Guid.NewGuid().ToString("N"));
    public FolderWatchTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Touch(string rel, string text = "x")
    {
        var p = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    private FolderWatch Watch(bool dirs = true) => new(_dir, SongLibrary.IsListed, dirs);

    [Fact]
    public void First_poll_is_the_baseline_and_an_unchanged_tree_reports_nothing()
    {
        Touch("Song/a.vmd");
        var w = Watch();
        Assert.False(w.Poll(out _));
        Assert.False(w.Poll(out var d));
        Assert.Equal(default, d);
    }

    [Fact]
    public void New_removed_and_changed_files_are_counted()
    {
        var a = Touch("Song/a.vmd");
        var b = Touch("loose.vmd");
        var w = Watch();
        w.Poll(out _);

        Touch("Song/c.wav");
        Assert.True(w.Poll(out var d1));
        Assert.Equal(new FolderDiff(1, 0, 0), d1);

        File.WriteAllText(a, "longer content");
        File.Delete(b);
        Assert.True(w.Poll(out var d2));
        Assert.Equal(new FolderDiff(0, 1, 1), d2);
        Assert.False(w.Poll(out _));   // the new baseline holds
    }

    [Fact]
    public void A_new_write_time_alone_is_a_change()
    {
        var a = Touch("Song/a.vmd");
        var w = Watch();
        w.Poll(out _);
        File.SetLastWriteTimeUtc(a, File.GetLastWriteTimeUtc(a).AddMinutes(5));
        Assert.True(w.Poll(out var d));
        Assert.Equal(new FolderDiff(0, 0, 1), d);
    }

    [Fact]
    public void A_rename_with_the_same_size_and_time_is_seen()
    {
        var a = Touch("Song/a.vmd");
        var w = Watch();
        w.Poll(out _);
        File.Move(a, Path.Combine(_dir, "Song", "b.vmd"));
        Assert.True(w.Poll(out var d));
        Assert.Equal(new FolderDiff(1, 1, 0), d);
    }

    [Fact]
    public void Unlisted_files_never_trigger_so_song_json_writes_dont_refresh()
    {
        Touch("Song/a.vmd");
        var w = Watch();
        w.Poll(out _);
        Touch("Song/song.json", "{}");
        Touch("readme.txt");
        Touch("Song/x.vmdx");
        Assert.False(w.Poll(out _));
    }

    [Fact]
    public void Folders_count_only_when_tracked()
    {
        var tracked = Watch(dirs: true);
        var untracked = Watch(dirs: false);
        tracked.Poll(out _);
        untracked.Poll(out _);
        Directory.CreateDirectory(Path.Combine(_dir, "New song"));
        Assert.True(tracked.Poll(out var d));
        Assert.Equal(new FolderDiff(1, 0, 0), d);
        Assert.False(untracked.Poll(out _));
    }

    [Fact]
    public void Reset_takes_a_new_baseline_and_a_missing_folder_reads_as_empty()
    {
        var w = new FolderWatch(Path.Combine(_dir, "nope"), SongLibrary.IsListed, true);
        Assert.False(w.Poll(out _));
        Assert.False(w.Poll(out _));
        var w2 = Watch();
        w2.Poll(out _);
        Touch("a.vmd");
        w2.Reset();
        Assert.False(w2.Poll(out _));   // baseline again, the new file is in it
        Assert.False(w2.Poll(out _));
    }

    // ── FolderPoller: synchronous run / post ──────────────────────────────────────────────────────────────────────
    private sealed class Pump
    {
        public readonly List<Action> Runs = new(), Posts = new();
        public void Drain() { while (Runs.Count > 0 || Posts.Count > 0) { Flush(Runs); Flush(Posts); } }
        private static void Flush(List<Action> l) { var c = l.ToArray(); l.Clear(); foreach (var a in c) a(); }
    }

    private (FolderPoller P, Pump Q) Poller()
    {
        var q = new Pump();
        return (new FolderPoller(Watch(), q.Runs.Add, q.Posts.Add), q);
    }

    [Fact]
    public void Poller_walks_every_interval_and_flags_a_change_once()
    {
        Touch("Song/a.vmd");
        var (p, q) = Poller();
        p.Tick(true, 0f); q.Drain();             // baseline
        Assert.False(p.Pending);
        Touch("Song/b.vmd");
        p.Tick(true, 1f); q.Drain();             // not due yet
        Assert.False(p.Pending);
        p.Tick(true, FolderPoller.Interval); q.Drain();
        Assert.True(p.Pending);
        Assert.True(p.Take(out var d));
        Assert.Equal(new FolderDiff(1, 0, 0), d);
        Assert.False(p.Take(out _));
    }

    [Fact]
    public void Poller_keeps_one_walk_in_flight_and_sums_changes_while_the_apply_waits()
    {
        Touch("Song/a.vmd");
        var (p, q) = Poller();
        p.Tick(true, 0f); q.Drain();
        Touch("Song/b.vmd");
        p.Tick(true, 2f);
        p.Tick(true, 4f);                        // still busy: no second walk queued
        Assert.Single(q.Runs);
        q.Drain();
        Touch("Song/c.vmd");
        p.Tick(true, 6f); q.Drain();
        Assert.True(p.Take(out var d));
        Assert.Equal(new FolderDiff(2, 0, 0), d);
    }

    [Fact]
    public void Poller_hidden_drops_the_pending_change_and_rebaselines_on_show()
    {
        Touch("Song/a.vmd");
        var (p, q) = Poller();
        p.Tick(true, 0f); q.Drain();
        Touch("Song/b.vmd");
        p.Tick(true, 2f);                        // walk in flight …
        p.Tick(false, 2.1f);                     // … window hidden before it reports
        q.Drain();
        Assert.False(p.Pending);
        Touch("Song/c.vmd");                     // changed while hidden: the open refresh covers it
        p.Tick(true, 10f); q.Drain();            // new baseline
        Assert.False(p.Pending);
        p.Dispose();
        Touch("Song/d.vmd");
        p.Tick(true, 20f); q.Drain();
        Assert.False(p.Pending);
        Assert.Empty(q.Runs);
    }
}
