using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.PhotoStudio.FreeCam;

namespace Stellar.PhotoStudio.Posing;

/// <summary>The Expression list's rows (approved prototype ps-expression-list.html): "None" first — a null row — then the
/// chosen source with ★ favourites on top; and the ‹ › step through those rows. Same rules as the Pose list
/// (<see cref="CatalogFilter{T}"/>).</summary>
internal static class ExpressionFilter
{
    private static readonly CatalogFilter<ExpressionInfo> Filter = new(e => e.Id, e => e.Name, e => e.Kind);

    /// <summary>The rows for <paramref name="source"/>. "None" (null) is left out while something is searched, and when there
    /// is no expression to show (the list then shows a note instead).</summary>
    public static List<ExpressionInfo?> Rows(PoseSource source, IReadOnlyList<ExpressionInfo> all,
        IReadOnlyList<ExpressionInfo> unlocked, string query, IReadOnlyList<int> favourites)
    {
        var found = Filter.Apply(source, all, unlocked, query, favourites);
        var rows = new List<ExpressionInfo?>(found.Count + 1);
        if (found.Count == 0) return rows;
        if (string.IsNullOrWhiteSpace(query)) rows.Add(null);
        rows.AddRange(found);
        return rows;
    }

    /// <summary>The row <paramref name="direction"/> steps to from <paramref name="current"/> (null = no expression set),
    /// wrapping; from one the rows don't hold, the first (›) or the last (‹). False when there are no rows.</summary>
    public static bool Step(IReadOnlyList<ExpressionInfo?> rows, ExpressionInfo? current, int direction, out ExpressionInfo? next)
    {
        next = null;
        var n = rows.Count;
        if (n == 0) return false;
        var at = -1;
        for (var i = 0; i < n && at < 0; i++)
            if (rows[i]?.Id == current?.Id) at = i;
        if (at < 0) next = rows[direction >= 0 ? 0 : n - 1];
        else next = rows[((at + Math.Sign(direction)) % n + n) % n];
        return true;
    }

    public static bool SourceEmpty(PoseSource source, IReadOnlyList<ExpressionInfo> all, IReadOnlyList<ExpressionInfo> unlocked) =>
        Filter.SourceEmpty(source, all, unlocked);

    public static void FillOwned(HashSet<int> owned, IReadOnlyList<ExpressionInfo> unlocked) => Filter.FillOwned(owned, unlocked);

    /// <summary>Whether a row shows "not owned": only in All, for an expression outside <paramref name="owned"/>; never None.</summary>
    public static bool ShowsNotOwned(PoseSource source, ExpressionInfo? e, HashSet<int> owned) =>
        source == PoseSource.All && e is not null && !owned.Contains(e.Id);
}
