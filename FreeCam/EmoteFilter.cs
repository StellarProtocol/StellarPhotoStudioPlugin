using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.PhotoStudio.FreeCam;

/// <summary>Which poses the Pose list shows (approved prototype "photostudio-all-poses" option A, saved as
/// <c>freecam.poseFilter</c>) and which faces the Expression list shows (<c>freecam.expressionFilter</c>). The int values are
/// the saved values and the segment order.</summary>
internal enum PoseSource
{
    /// <summary>Every player pose in the game (<c>IEmotes.All</c>, <see cref="EmoteKind.Player"/>), unlocked or not.</summary>
    All = 0,
    /// <summary>Today's list: the unlocked emotes (<c>IEmotes.Unlocked</c>).</summary>
    Mine = 1,
    /// <summary>Photo-partner NPC body actions (<c>IEmotes.All</c>, <see cref="EmoteKind.Npc"/>) and faces
    /// (<c>IPosing.AllExpressions</c>).</summary>
    Npc = 2,
}

/// <summary>The Pose list: the chosen source, search by name (case-insensitive), ★ favourites first, the source's order
/// otherwise (wheel order for Mine, id order for All / NPC).</summary>
internal static class EmoteFilter
{
    private static readonly CatalogFilter<EmoteInfo> Filter = new(e => e.Id, e => e.Name, e => e.Kind);

    public static List<EmoteInfo> Apply(IReadOnlyList<EmoteInfo> all, string query, IReadOnlyList<int> favourites) =>
        Filter.Apply(all, null, query, favourites);

    /// <summary>The list for <paramref name="source"/>: <paramref name="unlocked"/> for Mine, otherwise
    /// <paramref name="all"/> narrowed to that source's kind.</summary>
    public static List<EmoteInfo> Apply(PoseSource source, IReadOnlyList<EmoteInfo> all, IReadOnlyList<EmoteInfo> unlocked,
        string query, IReadOnlyList<int> favourites) => Filter.Apply(source, all, unlocked, query, favourites);

    /// <summary>True when the source has nothing before any search (the "appear once you are in the world" note).</summary>
    public static bool SourceEmpty(PoseSource source, IReadOnlyList<EmoteInfo> all, IReadOnlyList<EmoteInfo> unlocked) =>
        Filter.SourceEmpty(source, all, unlocked);

    /// <summary>Refills <paramref name="owned"/> with the unlocked ids (reused set: rebuilt when the emote lists change, never
    /// per row or per frame). "not owned" = in All but not in this set.</summary>
    public static void FillOwned(HashSet<int> owned, IReadOnlyList<EmoteInfo> unlocked) => Filter.FillOwned(owned, unlocked);

    /// <summary>Whether a row of <paramref name="source"/> shows "not owned": only in All, for an id outside
    /// <paramref name="owned"/>.</summary>
    public static bool ShowsNotOwned(PoseSource source, EmoteInfo e, HashSet<int> owned) =>
        source == PoseSource.All && !owned.Contains(e.Id);
}
