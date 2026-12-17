using System.Collections.Generic;

namespace Stellar.PhotoStudio.Posing;

/// <summary>
/// Stable "#n" numbers for several summons of the same player (Pose › "+ Summon" may summon a player again; Motion
/// Studio's Clone player dancers are summons of this plugin too). A summon gets the lowest number free for its
/// character id when it is first seen and keeps it while it lives — sending #1 away does NOT renumber #2 — and the
/// number is freed when it leaves. A player with one summon out shows no number (<see cref="NumberOf"/> answers 0).
/// <para>Fed from <c>ISummons.Changed</c> only (event-driven, never per frame): <see cref="Begin"/>, <see cref="See"/>
/// for every live summon oldest first, <see cref="End"/>. Allocates only for a summon seen the first time.</para>
/// Pure (ids and character ids as longs) so it is unit-tested without the framework. Main thread.
/// </summary>
internal sealed class SummonNumbers
{
    private sealed class Entry
    {
        public long CharId;
        public int No;
        public int Seen;
    }

    private readonly Dictionary<long, Entry> _byId = new();
    private readonly List<long> _gone = new();
    private readonly List<(long Id, long CharId)> _new = new();
    private int _pass;

    /// <summary>Starts a sync pass.</summary>
    public void Begin()
    {
        _pass++;
        _new.Clear();
    }

    /// <summary>A live summon (loading or ready). New ones are numbered in <see cref="End"/>, after the gone ones freed
    /// theirs — so a summon that replaces #1 in the same change takes #1, not #3.</summary>
    public void See(long id, long charId)
    {
        if (_byId.TryGetValue(id, out var e)) e.Seen = _pass;
        else _new.Add((id, charId));
    }

    /// <summary>Ends the pass: frees the numbers of summons not seen, numbers the new ones (in the order seen = oldest
    /// first). True when anything changed (a cached display name may now be stale).</summary>
    public bool End()
    {
        _gone.Clear();
        foreach (var kv in _byId)
            if (kv.Value.Seen != _pass) _gone.Add(kv.Key);
        foreach (var id in _gone) _byId.Remove(id);
        foreach (var (id, charId) in _new)
            if (!_byId.ContainsKey(id))   // the same id twice in one pass: number it once
                _byId[id] = new Entry { CharId = charId, No = LowestFree(charId), Seen = _pass };
        var changed = _gone.Count > 0 || _new.Count > 0;
        _new.Clear();
        return changed;
    }

    /// <summary>The number to show after the name, or 0 = the plain name (unknown id, or the only summon of this player).</summary>
    public int NumberOf(long id)
    {
        if (!_byId.TryGetValue(id, out var e)) return 0;
        foreach (var o in _byId.Values)
            if (!ReferenceEquals(o, e) && o.CharId == e.CharId) return e.No;
        return 0;
    }

    /// <summary>How many live summons this player has (for tests and logs).</summary>
    public int CountOf(long charId)
    {
        var n = 0;
        foreach (var o in _byId.Values)
            if (o.CharId == charId) n++;
        return n;
    }

    // ≤ 20 summons in all (SummonOptions.MaxSummons): a linear probe is cheaper than any set.
    private int LowestFree(long charId)
    {
        for (var no = 1; ; no++)
        {
            var taken = false;
            foreach (var o in _byId.Values)
                if (o.CharId == charId && o.No == no) { taken = true; break; }
            if (!taken) return no;
        }
    }
}
