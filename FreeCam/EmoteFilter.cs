using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.PhotoStudio.FreeCam;

/// <summary>Which poses the Pose list shows (approved prototype "photostudio-all-poses" option A, saved as
/// <c>freecam.poseFilter</c>). The int values are the saved values and the segment order.</summary>
internal enum PoseSource
{
    /// <summary>Every player pose in the game (<c>IEmotes.All</c>, <see cref="EmoteKind.Player"/>), unlocked or not.</summary>
    All = 0,
    /// <summary>Today's list: the unlocked emotes (<c>IEmotes.Unlocked</c>).</summary>
    Mine = 1,
    /// <summary>Photo-partner NPC body actions (<c>IEmotes.All</c>, <see cref="EmoteKind.Npc"/>). In-game test option; to drop
    /// it, delete this value, its segment label and its catalog key — nothing else depends on it.</summary>
    Npc = 2,
}

/// <summary>The Pose list: the chosen source, search by name (case-insensitive), ★ favourites first, the source's order
/// otherwise (wheel order for Mine, id order for All / NPC).</summary>
internal static class EmoteFilter
{
    public static List<EmoteInfo> Apply(IReadOnlyList<EmoteInfo> all, string query, IReadOnlyList<int> favourites) =>
        Apply(all, null, query, favourites);

    /// <summary>The list for <paramref name="source"/>: <paramref name="unlocked"/> for Mine, otherwise
    /// <paramref name="all"/> narrowed to that source's kind.</summary>
    public static List<EmoteInfo> Apply(PoseSource source, IReadOnlyList<EmoteInfo> all, IReadOnlyList<EmoteInfo> unlocked,
        string query, IReadOnlyList<int> favourites) => source switch
    {
        PoseSource.Mine => Apply(unlocked, null, query, favourites),
        PoseSource.Npc => Apply(all, EmoteKind.Npc, query, favourites),
        _ => Apply(all, EmoteKind.Player, query, favourites),
    };

    /// <summary>True when the source has nothing before any search (the "appear once you are in the world" note).</summary>
    public static bool SourceEmpty(PoseSource source, IReadOnlyList<EmoteInfo> all, IReadOnlyList<EmoteInfo> unlocked)
    {
        if (source == PoseSource.Mine) return unlocked.Count == 0;
        var kind = source == PoseSource.Npc ? EmoteKind.Npc : EmoteKind.Player;
        foreach (var e in all)
            if (e.Kind == kind) return false;
        return true;
    }

    /// <summary>Refills <paramref name="owned"/> with the unlocked ids (reused set: rebuilt when the emote lists change, never
    /// per row or per frame). "not owned" = in All but not in this set.</summary>
    public static void FillOwned(HashSet<int> owned, IReadOnlyList<EmoteInfo> unlocked)
    {
        owned.Clear();
        foreach (var e in unlocked) owned.Add(e.Id);
    }

    /// <summary>Whether a row of <paramref name="source"/> shows "not owned": only in All, for an id outside
    /// <paramref name="owned"/>.</summary>
    public static bool ShowsNotOwned(PoseSource source, EmoteInfo e, HashSet<int> owned) =>
        source == PoseSource.All && !owned.Contains(e.Id);

    private static List<EmoteInfo> Apply(IReadOnlyList<EmoteInfo> list, EmoteKind? kind, string query, IReadOnlyList<int> favourites)
    {
        var q = query.Trim();
        var favs = new HashSet<int>(favourites);
        var top = new List<EmoteInfo>();
        var rest = new List<EmoteInfo>();
        foreach (var e in list)
        {
            if (kind is { } k && e.Kind != k) continue;
            if (q.Length > 0 && e.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
            (favs.Contains(e.Id) ? top : rest).Add(e);
        }
        top.AddRange(rest);
        return top;
    }
}
