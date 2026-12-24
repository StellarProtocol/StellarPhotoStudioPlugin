using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.PhotoStudio.FreeCam;

/// <summary>The rules the Pose list and the Expression list share (<see cref="EmoteFilter"/>, <see cref="Posing.ExpressionFilter"/>):
/// the chosen source, search by name (case-insensitive), ★ favourites first, the source's own order otherwise (the game's
/// order for Mine, id order for All / NPC).</summary>
internal sealed class CatalogFilter<T> where T : class
{
    private readonly Func<T, int> _id;
    private readonly Func<T, string> _name;
    private readonly Func<T, EmoteKind> _kind;

    public CatalogFilter(Func<T, int> id, Func<T, string> name, Func<T, EmoteKind> kind)
    {
        _id = id;
        _name = name;
        _kind = kind;
    }

    /// <summary>The list for <paramref name="source"/>: <paramref name="unlocked"/> for Mine, otherwise
    /// <paramref name="all"/> narrowed to that source's kind.</summary>
    public List<T> Apply(PoseSource source, IReadOnlyList<T> all, IReadOnlyList<T> unlocked, string query,
        IReadOnlyList<int> favourites) =>
        Apply(source == PoseSource.Mine ? unlocked : all, KindOf(source), query, favourites);

    public List<T> Apply(IReadOnlyList<T> list, EmoteKind? kind, string query, IReadOnlyList<int> favourites)
    {
        var q = query.Trim();
        var favs = new HashSet<int>(favourites);
        var top = new List<T>();
        var rest = new List<T>();
        foreach (var e in list)
        {
            if (kind is { } k && _kind(e) != k) continue;
            if (q.Length > 0 && _name(e).IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
            (favs.Contains(_id(e)) ? top : rest).Add(e);
        }
        top.AddRange(rest);
        return top;
    }

    /// <summary>True when the source has nothing before any search (the "appear once you are in the world" note).</summary>
    public bool SourceEmpty(PoseSource source, IReadOnlyList<T> all, IReadOnlyList<T> unlocked)
    {
        if (KindOf(source) is not { } kind) return unlocked.Count == 0;
        foreach (var e in all)
            if (_kind(e) == kind) return false;
        return true;
    }

    /// <summary>Refills <paramref name="owned"/> with the unlocked ids (reused set: rebuilt when the lists change, never per
    /// row or per frame). "not owned" = in All but not in this set.</summary>
    public void FillOwned(HashSet<int> owned, IReadOnlyList<T> unlocked)
    {
        owned.Clear();
        foreach (var e in unlocked) owned.Add(_id(e));
    }

    /// <summary>Mine is a list of its own (null); All and NPC are one kind of the whole catalogue.</summary>
    private static EmoteKind? KindOf(PoseSource source) => source switch
    {
        PoseSource.Mine => null,
        PoseSource.Npc => EmoteKind.Npc,
        _ => EmoteKind.Player,
    };
}
