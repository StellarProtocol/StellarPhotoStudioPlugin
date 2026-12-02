using System;
using System.Collections.Generic;
using System.IO;

namespace Stellar.PhotoStudio;

/// <summary>What changed between two walks of a watched folder: listed files (and, when folders are tracked, folders)
/// that are new, gone, or have a different size / write time.</summary>
internal readonly record struct FolderDiff(int Added, int Removed, int Changed)
{
    public FolderDiff Plus(FolderDiff o) => new(Added + o.Added, Removed + o.Removed, Changed + o.Changed);
}

/// <summary>
/// Auto refresh (Motion Studio motions folder, POSE panel poses folder — user-approved "auto", 2026-12-02): one walk of a
/// folder tree folded into a 64-bit signature of every listed file's path + size + write time (+ every folder's path when
/// <c>dirs</c>). The signature is a SUM of per-entry hashes, so it needs no sorting; only when it moved is the walk turned
/// into a path → (size, time) snapshot and diffed against the last one (the counts for the one log line). Files the folder
/// listing would not show (song.json, readme.txt …) are ignored, so the plugin's own song.json writes never trigger a
/// refresh. A folder's own write time is never hashed (it moves with every song.json save).
/// PURE MANAGED, used from ONE worker at a time (FolderPoller guarantees it); unit-tested on temp folders.
/// </summary>
internal sealed class FolderWatch
{
    // Same attributes as the listings (Directory.EnumerateFiles' compatible options skip nothing), but an unreadable
    // sub-folder is skipped instead of failing the whole walk.
    private static readonly EnumerationOptions Opts = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0,
    };

    private readonly string _root;
    private readonly Func<string, bool> _listed;
    private readonly bool _dirs;
    private readonly List<(string Path, long Size, long Ticks)> _walk = new();
    private Dictionary<string, (long Size, long Ticks)>? _last;
    private ulong _hash;

    public FolderWatch(string root, Func<string, bool> listed, bool dirs)
    {
        _root = root;
        _listed = listed;
        _dirs = dirs;
    }

    public ulong Hash => _hash;

    /// <summary>Forget the baseline: the next <see cref="Poll"/> takes a new one (watching resumed after a pause).</summary>
    public void Reset() { _last = null; _hash = 0; }

    /// <summary>Walk once. True when the signature differs from the last walk (<paramref name="diff"/> = the counts). The
    /// first walk after construction / <see cref="Reset"/> is the baseline (false). A walk that throws (folder deleted
    /// mid-walk) reports no change and keeps the old baseline.</summary>
    public bool Poll(out FolderDiff diff)
    {
        diff = default;
        try
        {
            if (!Walk(out var h)) return false;
            if (_last == null) { _last = Snapshot(); _hash = h; return false; }
            if (h == _hash) return false;
            var now = Snapshot();
            diff = Diff(_last, now);
            _last = now;
            _hash = h;
            return true;
        }
        finally { _walk.Clear(); }   // drop the walk's path strings until the next poll
    }

    private bool Walk(out ulong hash)
    {
        hash = 0;
        ulong sum = 0;
        int n = 0;
        try
        {
            var root = new DirectoryInfo(_root);
            if (root.Exists)
                foreach (var e in root.EnumerateFileSystemInfos("*", Opts))
                {
                    long size, ticks;
                    if (e is DirectoryInfo) { if (!_dirs) continue; size = -1; ticks = 0; }
                    else if (!_listed(e.FullName)) continue;
                    else { size = ((FileInfo)e).Length; ticks = e.LastWriteTimeUtc.Ticks; }
                    _walk.Add((e.FullName, size, ticks));
                    sum += Mix(PathHash(e.FullName, _root.Length) ^ Mix((ulong)size) ^ Mix((ulong)ticks * 31UL));
                    n++;
                }
        }
        catch (Exception) { return false; }
        hash = Mix(sum ^ (ulong)n);
        return true;
    }

    private Dictionary<string, (long Size, long Ticks)> Snapshot()
    {
        var d = new Dictionary<string, (long, long)>(_walk.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (p, s, t) in _walk) d[p] = (s, t);
        return d;
    }

    private static FolderDiff Diff(Dictionary<string, (long Size, long Ticks)> last, Dictionary<string, (long Size, long Ticks)> now)
    {
        int added = 0, changed = 0;
        foreach (var kv in now)
        {
            if (!last.TryGetValue(kv.Key, out var old)) added++;
            else if (old != kv.Value) changed++;
        }
        return new FolderDiff(added, last.Count - (now.Count - added), changed);
    }

    // FNV-1a over the path below the root, case-folded (Windows paths: "A.vmd" → "a.vmd" is no change). No substring.
    private static ulong PathHash(string path, int from)
    {
        ulong h = 14695981039346656037UL;
        for (int i = Math.Min(from, path.Length); i < path.Length; i++)
        {
            h ^= char.ToUpperInvariant(path[i]);
            h *= 1099511628211UL;
        }
        return h;
    }

    // SplitMix64 finalizer: spreads every input bit so a sum of entries can't cancel out easily.
    private static ulong Mix(ulong x)
    {
        x ^= x >> 30; x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 27; x *= 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }
}

/// <summary>
/// Drives a <see cref="FolderWatch"/> from a main-thread tick: while active, one walk every <see cref="Interval"/> s on a
/// worker (<c>run</c>); the result comes back through <c>post</c> (IFramework.Post) as a bare "changed" flag + counts, so
/// the main thread never touches the file system. At most ONE walk is in flight. Going inactive (window / section hidden,
/// out of the world) stops polling, drops a pending change and re-baselines on the next activation (the caller refreshes
/// on open anyway). PURE (the two delegates make it testable synchronously).
/// </summary>
internal sealed class FolderPoller
{
    public const float Interval = 2f;

    private readonly FolderWatch _watch;
    private readonly Action<Action> _run, _post;
    private bool _active, _busy, _reset = true, _dead, _pending;
    private int _gen;
    private float _next;
    private FolderDiff _diff;

    public FolderPoller(FolderWatch watch, Action<Action> run, Action<Action> post)
    {
        _watch = watch;
        _run = run;
        _post = post;
    }

    /// <summary>A change was seen and not taken yet (the caller applies it when nothing is in the way).</summary>
    public bool Pending => _pending;

    /// <summary>Main thread, from the owner's tick (cheap: a few field checks unless a walk is due).</summary>
    public void Tick(bool active, float now)
    {
        if (_dead) return;
        if (!active) { if (_active) Stop(); return; }
        if (!_active) { _active = true; _next = now; }   // first walk at once = the baseline
        if (_busy || now < _next) return;
        _busy = true;
        _next = now + Interval;
        int gen = _gen;
        bool reset = _reset;
        _reset = false;
        var watch = _watch;
        _run(() =>
        {
            bool changed = false;
            FolderDiff d = default;
            try
            {
                if (reset) watch.Reset();
                changed = watch.Poll(out d);
            }
            catch (Exception) { }
            _post(() => Done(gen, changed, d));
        });
    }

    private void Done(int gen, bool changed, FolderDiff d)
    {
        _busy = false;
        if (_dead || gen != _gen || !changed) return;
        _diff = _pending ? _diff.Plus(d) : d;   // several changes while the apply waits: one refresh, summed counts
        _pending = true;
    }

    /// <summary>Take the pending change (false = none).</summary>
    public bool Take(out FolderDiff diff)
    {
        diff = _diff;
        if (!_pending) return false;
        _pending = false;
        _diff = default;
        return true;
    }

    /// <summary>Stop watching: a walk in flight is ignored, the next activation takes a new baseline.</summary>
    public void Stop()
    {
        _active = false;
        _gen++;
        _pending = false;
        _diff = default;
        _reset = true;
    }

    /// <summary>Plugin dispose: never walks or reports again.</summary>
    public void Dispose()
    {
        Stop();
        _dead = true;
    }
}
