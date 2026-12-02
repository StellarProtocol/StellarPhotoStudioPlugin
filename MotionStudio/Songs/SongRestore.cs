using System;
using System.Collections.Generic;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio.Songs;

// "Use this song" on a setup saved WITH sources (12-02, user decisions): the line-up is rebuilt — copies as copies, players
// re-fetched by charId, monsters re-made from their body — one add at a time in the saved order, then each one's dance /
// layers / placement applied when it lands (MotionStudio.SongRestore.cs drives it). This file is the PURE part:
//   - which saved positions become which add steps (position 0 is always You, never an add);
//   - whether the stage already IS that line-up (same kinds + ids in the same order → no re-fetch, files + places only);
//   - a saved player's charId is only ever digits (Lua printed it; ≤ 15 digits = exact as a Lua number) — anything else
//     cannot be re-fetched and fails the step (it is NEVER replaced by a copy of you: user rule "only spawn my own copy
//     when there is no data saved");
//   - placement ⇄ offsets relative to YOUR spot + facing (PlaceMath anchor frame), rounded for the file.
// A setup with no source on any dancer is an OLD setup: not planned here (SongPlanner + copies of you, as before).
// PURE (unit-tested).
internal enum RestoreKind { You, Copy, Player, Monster, Unknown }

/// <summary>What a stage dancer is (for the "stage already matches" check). CharId / ModelId only for player / monster.</summary>
internal readonly record struct StageSource(RestoreKind Kind, string CharId = "", int ModelId = 0);

internal sealed class RestoreStep
{
    public int Pos;                 // saved position (1 = Copy 1, …) = index into the SongPlan's Dancers
    public RestoreKind Kind;
    public string CharId = "", Name = "";
    public int ModelId;
    public SongPlace? Place;
    public bool Valid;              // false = can't be re-made from what was saved (bad charId / no model id / unknown kind)
}

internal static class SongRestore
{
    public const string KindYou = "you", KindCopy = "copy", KindPlayer = "player", KindMonster = "monster";
    public const int MaxCharIdDigits = 15;   // a Lua number (double) holds every 15-digit integer exactly

    public static RestoreKind KindOf(SongSource? s) => s == null ? RestoreKind.Copy : s.Kind?.ToLowerInvariant() switch
    {
        KindYou => RestoreKind.You, KindCopy => RestoreKind.Copy, KindPlayer => RestoreKind.Player, KindMonster => RestoreKind.Monster,
        _ => RestoreKind.Unknown,   // a newer file's kind: not guessed (no copy of you in its place)
    };

    public static SongSource Source(RestoreKind kind, string? charId = null, int modelId = 0, string? name = null) => kind switch
    {
        RestoreKind.You => new SongSource { Kind = KindYou },
        RestoreKind.Player => new SongSource { Kind = KindPlayer, CharId = charId ?? "", Name = name },
        RestoreKind.Monster => new SongSource { Kind = KindMonster, ModelId = modelId, Name = name },
        _ => new SongSource { Kind = KindCopy },
    };

    public static bool ValidCharId(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > MaxCharIdDigits || s == "0") return false;
        foreach (char c in s) if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>A saved charId as the number the summon service takes (fw 2.38 ISummons.Summon); 0 = not a valid charId
    /// (<see cref="ValidCharId"/>: plain digits, ≤ 15 of them, not "0").</summary>
    public static long CharIdOf(string? s) =>
        ValidCharId(s) && long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long v)
            ? v : 0L;

    /// <summary>Where a saved dancer stands in the world when the line-up is rebuilt: the restore's anchor (YOUR spot +
    /// facing at Use this song) ⊕ the saved offsets — the same anchor frame and clamps Place mode writes with
    /// (<see cref="ToOffsets"/> → <see cref="PlaceMath.World(V3, double, double, double, double)"/>). No saved place = on
    /// the anchor, facing its way. Used to summon a saved player right at its place.</summary>
    public static void WorldAt(V3 anchor, double anchorYaw, SongPlace? p, out V3 pos, out double yaw)
    {
        if (p == null) { pos = anchor; yaw = PlaceMath.WrapDeg(anchorYaw); return; }
        ToOffsets(p, out double side, out double fwd, out double up, out double turn);
        pos = PlaceMath.World(anchor, anchorYaw, side, fwd, up);
        yaw = PlaceMath.WorldYaw(anchorYaw, turn);
    }

    /// <summary>The add steps for saved positions 1..n−1 (n = the planned dancer count, ≤ maxDancers), in saved order.</summary>
    public static List<RestoreStep> Steps(SongSetup setup, int maxDancers)
    {
        var steps = new List<RestoreStep>();
        int n = Math.Min(setup.Dancers.Count, Math.Max(0, maxDancers));
        for (int k = 1; k < n; k++)
        {
            var sd = setup.Dancers[k];
            var kind = KindOf(sd.Source);
            var st = new RestoreStep { Pos = k, Kind = kind, Place = sd.Place, Name = sd.Source?.Name ?? "" };
            switch (kind)
            {
                case RestoreKind.Copy: st.Valid = true; break;
                case RestoreKind.Player:
                    st.CharId = sd.Source!.CharId ?? "";
                    st.Valid = ValidCharId(st.CharId);
                    break;
                case RestoreKind.Monster:
                    st.ModelId = sd.Source!.ModelId ?? 0;
                    st.Valid = st.ModelId > 0;
                    break;
                default: st.Valid = false; break;   // "you" past row 0, or an unknown kind
            }
            if (st.Name.Length == 0) st.Name = st.Kind == RestoreKind.Player && st.CharId.Length > 0 ? "UID " + st.CharId
                : st.Kind == RestoreKind.Monster && st.ModelId > 0 ? "#" + st.ModelId : "?";
            steps.Add(st);
        }
        return steps;
    }

    /// <summary>The copies on stage (You excluded, stage order) already are the saved line-up: same count, and each one
    /// the same kind (+ charId / model id). Then nothing is removed or re-fetched.</summary>
    public static bool StageMatches(IReadOnlyList<StageSource> stage, IReadOnlyList<RestoreStep> steps)
    {
        if (stage.Count != steps.Count) return false;
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var g = stage[i];
            if (!s.Valid || g.Kind != s.Kind) return false;
            if (s.Kind == RestoreKind.Player && !string.Equals(g.CharId, s.CharId, StringComparison.Ordinal)) return false;
            if (s.Kind == RestoreKind.Monster && g.ModelId != s.ModelId) return false;
        }
        return true;
    }

    /// <summary>A dancer standing at <paramref name="pos"/> facing <paramref name="yaw"/> as offsets from YOUR spot + facing
    /// (Side / Forward along your axes, Height = world Y difference, Turn = yaw difference) — rounded to mm / 0.1°. null =
    /// it stands on your spot facing your way (nothing to save).</summary>
    public static SongPlace? ToPlace(V3 you, double youYaw, V3 pos, double yaw)
    {
        PlaceMath.ToOffsets(pos - you, youYaw, out double side, out double fwd);
        double up = pos.Y - you.Y, turn = PlaceMath.WrapDeg(yaw - youYaw);
        var p = new SongPlace { Side = Math.Round(side, 3), Forward = Math.Round(fwd, 3), Height = Math.Round(up, 3), Turn = Math.Round(turn, 1) };
        return PlaceMath.IsOffset(p.Side, p.Forward, p.Height, p.Turn) ? p : null;
    }

    /// <summary>Saved offsets → Place mode offsets (clamped to the copy ranges, Turn wrapped; NaN / ∞ → 0).</summary>
    public static void ToOffsets(SongPlace p, out double side, out double fwd, out double up, out double turn)
    {
        side = PlaceMath.ClampSide(Finite(p.Side));
        fwd = PlaceMath.ClampFwd(Finite(p.Forward));
        up = PlaceMath.ClampUp(Finite(p.Height));
        turn = PlaceMath.WrapDeg(Finite(p.Turn));
    }

    private static double Finite(double v) => double.IsFinite(v) ? v : 0.0;
}
