using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain;
using Stellar.PhotoStudio.FreeCam;
using Stellar.PhotoStudio.Posing;
using Stellar.PhotoStudio.Tests.FreeCam;
using Xunit;

namespace Stellar.PhotoStudio.Tests.Posing;

// Pose › EXPRESSION as a list like the poses (approved prototype ps-expression-list.html): [All | Mine | NPC], "None" first,
// favourites after it, ‹ › over the rows as they are filtered now.
public sealed class ExpressionFilterTests
{
    private static readonly ExpressionInfo[] Catalog =
    {
        new(1001, "Neutral", 301, 401), new(1002, "Smile", 302, 402), new(1017, "Shy", 317, 417),
        new(2001, "Airona - Normal", 16, 16) { Kind = EmoteKind.Npc }, new(2013, "Airona - Shy", 28, 28) { Kind = EmoteKind.Npc },
        new(2093, "Darya - Evil", 108, 108) { Kind = EmoteKind.Npc },
    };
    private static readonly ExpressionInfo[] Unlocked = { new(1002, "Smile", 302, 402), new(1001, "Neutral", 301, 401) };   // the game's order

    private static List<ExpressionInfo?> Rows(PoseSource s, string q = "", params int[] favs) =>
        ExpressionFilter.Rows(s, Catalog, Unlocked, q, favs);

    // 0 = the "None" row.
    private static int[] Ids(PoseSource s, string q = "", params int[] favs) => Rows(s, q, favs).Select(e => e?.Id ?? 0).ToArray();

    [Fact]
    public void Each_filter_lists_none_first_then_its_own_expressions()
    {
        Assert.Equal(new[] { 0, 1001, 1002, 1017 }, Ids(PoseSource.All));     // locked too, no NPC faces
        Assert.Equal(new[] { 0, 1002, 1001 }, Ids(PoseSource.Mine));          // the game's order
        Assert.Equal(new[] { 0, 2001, 2013, 2093 }, Ids(PoseSource.Npc));
    }

    [Fact]
    public void Favourites_come_right_after_none()
    {
        Assert.Equal(new[] { 0, 1017, 1001, 1002 }, Ids(PoseSource.All, "", 1017, 2013));
        Assert.Equal(new[] { 0, 2013, 2093, 2001 }, Ids(PoseSource.Npc, "", 2093, 2013));
    }

    [Fact]
    public void Searching_hides_none_and_matches_the_npc_or_the_mood()
    {
        Assert.Equal(new[] { 2001, 2013 }, Ids(PoseSource.Npc, "airona"));
        Assert.Equal(new[] { 2013 }, Ids(PoseSource.Npc, " SHY "));
        Assert.Equal(new[] { 1017 }, Ids(PoseSource.All, "shy"));
        Assert.Equal(new[] { 0, 1001, 1002, 1017 }, Ids(PoseSource.All, "  "));   // blank is no search
        Assert.Empty(Ids(PoseSource.All, "zzz"));
    }

    [Fact]
    public void An_empty_source_has_no_rows_and_is_told_apart_from_no_matches()
    {
        var none = Array.Empty<ExpressionInfo>();
        Assert.Empty(ExpressionFilter.Rows(PoseSource.Mine, Catalog, none, "", new int[0]));
        Assert.True(ExpressionFilter.SourceEmpty(PoseSource.Mine, Catalog, none));
        Assert.True(ExpressionFilter.SourceEmpty(PoseSource.All, none, Unlocked));
        Assert.True(ExpressionFilter.SourceEmpty(PoseSource.Npc, Unlocked, Unlocked));
        Assert.False(ExpressionFilter.SourceEmpty(PoseSource.Npc, Catalog, none));
    }

    [Fact]
    public void Not_owned_shows_only_in_All_and_never_on_none()
    {
        var owned = new HashSet<int> { 5 };
        ExpressionFilter.FillOwned(owned, Unlocked);
        Assert.Equal(new HashSet<int> { 1001, 1002 }, owned);
        Assert.True(ExpressionFilter.ShowsNotOwned(PoseSource.All, Catalog[2], owned));
        Assert.False(ExpressionFilter.ShowsNotOwned(PoseSource.All, Catalog[0], owned));
        Assert.False(ExpressionFilter.ShowsNotOwned(PoseSource.All, null, owned));
        Assert.False(ExpressionFilter.ShowsNotOwned(PoseSource.Npc, Catalog[3], owned));
        Assert.False(ExpressionFilter.ShowsNotOwned(PoseSource.Mine, Catalog[2], owned));
    }

    private static int Step(List<ExpressionInfo?> rows, ExpressionInfo? from, int dir)
    {
        Assert.True(ExpressionFilter.Step(rows, from, dir, out var next));
        return next?.Id ?? 0;
    }

    [Fact]
    public void Steps_walk_the_rows_none_included_and_wrap()
    {
        var rows = Rows(PoseSource.Mine);   // None, 1002, 1001
        Assert.Equal(1002, Step(rows, null, 1));
        Assert.Equal(1001, Step(rows, null, -1));
        Assert.Equal(0, Step(rows, Catalog[0], 1));
        Assert.Equal(0, Step(rows, Catalog[1], -1));   // matched by id: another instance of the same expression
    }

    [Fact]
    public void Steps_from_one_outside_the_rows_start_at_either_end()
    {
        var npc = Rows(PoseSource.Npc);
        Assert.Equal(0, Step(npc, Catalog[1], 1));       // the first entry is None
        Assert.Equal(2093, Step(npc, Catalog[1], -1));
        var search = Rows(PoseSource.Npc, "airona");
        Assert.Equal(2001, Step(search, null, 1));       // None is hidden while searching, so "none" is outside too
        Assert.Equal(2013, Step(search, null, -1));
        Assert.Equal(2001, Step(search, Catalog[4], 1)); // wraps inside the search
        Assert.False(ExpressionFilter.Step(Rows(PoseSource.All, "zzz"), null, 1, out _));
    }

    [Fact]
    public void Filter_and_favourites_are_saved_apart_from_the_pose_ones()
    {
        var cfg = new MemConfigSection();
        var s = new FreeCamSettings(cfg);
        Assert.Equal(PoseSource.All, s.ExpressionFilter);
        Assert.Empty(s.ExpressionFavourites);
        s.SetExpressionFilter(PoseSource.Npc);
        s.ToggleExpressionFavourite(2013);
        s.ToggleExpressionFavourite(1017);
        s.ToggleExpressionFavourite(1017);
        s.ToggleFavourite(9001);
        var again = new FreeCamSettings(cfg);
        Assert.Equal(PoseSource.Npc, again.ExpressionFilter);
        Assert.Equal(PoseSource.All, again.PoseFilter);
        Assert.Equal(new[] { 2013 }, again.ExpressionFavourites);
        Assert.Equal(new[] { 9001 }, again.Favourites);
        Assert.True(again.IsExpressionFavourite(2013));
        Assert.False(again.IsFavourite(2013));
        Assert.False(again.IsExpressionFavourite(9001));
    }

    [Fact]
    public void Invalid_saved_values_fall_back()
    {
        var cfg = new MemConfigSection();
        cfg.Values["freecam.expressionFilter"] = 9;
        cfg.Values["freecam.expressionFavourites"] = "2013, x,,2013,1002";
        var s = new FreeCamSettings(cfg);
        Assert.Equal(PoseSource.All, s.ExpressionFilter);
        Assert.Equal(new[] { 2013, 1002 }, s.ExpressionFavourites);
    }
}

// The controller keeps the expression itself, not a list position: an NPC face, a locked one and a filter change all keep it.
public sealed class PosingExpressionTests
{
    private static List<ExpressionInfo?> View(PosingRig r, PoseSource source = PoseSource.Mine) =>
        ExpressionFilter.Rows(source, r.Ctl.AllExpressions, r.Ctl.Expressions, "", Array.Empty<int>());

    private static ExpressionInfo Face(PosingRig r, int id) => r.Ctl.AllExpressions.Single(e => e.Id == id);

    [Fact]
    public void Cycling_goes_through_none_and_wraps()
    {
        var r = new PosingRig();
        r.Ctl.CycleExpression(View(r), 1);
        Assert.Equal("Angry", r.Ctl.State.Expression!.Name);
        r.Ctl.CycleExpression(View(r), 1);
        r.Ctl.CycleExpression(View(r), 1);
        Assert.Null(r.Ctl.State.Expression);
        r.Ctl.CycleExpression(View(r), -1);
        Assert.Equal(new[] { "face 1003 hold=True", "face 1015 hold=True", "face 0 hold=True", "face 1015 hold=True" }, r.Target(1).Calls);
    }

    [Fact]
    public void Cycling_an_empty_list_touches_nobody()
    {
        var r = new PosingRig();
        r.Ctl.CycleExpression(new List<ExpressionInfo?>(), 1);
        Assert.Empty(r.Posing.Targets);
    }

    [Fact]
    public void Npc_and_locked_faces_are_applied_and_kept_by_hold_and_none_clears()
    {
        var r = new PosingRig();
        r.Ctl.SelectExpression(Face(r, 2013));
        r.Ctl.ToggleHold();
        Assert.Equal(2013, r.Ctl.State.Expression!.Id);
        r.Ctl.SelectExpression(Face(r, 1025));
        r.Ctl.SelectExpression(null);
        r.Ctl.ToggleHold();   // nothing set: nothing to re-apply
        Assert.Null(r.Ctl.State.Expression);
        Assert.Equal(new[] { "face 2013 hold=True", "face 2013 hold=False", "face 1025 hold=False", "face 0 hold=False" }, r.Target(1).Calls);
    }

    [Fact]
    public void Hold_is_on_by_default_and_toggling_reapplies_the_face()
    {
        var r = new PosingRig();
        Assert.True(r.Ctl.State.Hold);
        r.Ctl.CycleExpression(View(r), 1);
        r.Ctl.ToggleHold();
        Assert.False(r.Ctl.State.Hold);
        Assert.Equal(new[] { "face 1003 hold=True", "face 1003 hold=False" }, r.Target(1).Calls);
    }

    [Fact]
    public void Each_person_keeps_their_own_face_copies_and_summons_too()
    {
        var r = new PosingRig();
        var summon = SummonIds.FromSerial(1);
        r.Ctl.SelectExpression(Face(r, 1003));
        r.Select(2);
        Assert.Null(r.Ctl.State.Expression);
        r.Ctl.SelectExpression(Face(r, 2013));
        r.Ctl.Select(summon);
        r.Ctl.SelectExpression(Face(r, 2001));
        r.Select(1);
        Assert.Equal(1003, r.Ctl.State.Expression!.Id);
        r.Select(2);
        Assert.Equal(2013, r.Ctl.State.Expression!.Id);
        r.Select(summon.Value);
        Assert.Equal(2001, r.Ctl.State.Expression!.Id);
        Assert.Equal("face 2001 hold=True", r.Target(summon.Value).Calls[^1]);
    }

    // The copy a move makes of you is the same person: the framework replays the face into it (PoseIntent), the panel keeps it.
    [Fact]
    public void Moving_yourself_into_a_copy_keeps_the_shown_face()
    {
        var r = new PosingRig();
        r.Ctl.SelectExpression(Face(r, 2013));
        r.Ctl.SetPlacement(1f, 0f, 0f);
        r.Target(1).Copy = true;
        r.Target(1).State = PoseTargetState.Ready;
        r.Posing.RaiseChanged();
        r.Ctl.OnPosingChanged();
        Assert.True(r.Ctl.HasCopy);
        Assert.Equal(2013, r.Ctl.State.Expression!.Id);
    }

    [Theory]
    [InlineData(true)]    // Reset this person on a ready copy: the copy stays, the face goes
    [InlineData(false)]   // Remove copy
    public void Resetting_a_person_forgets_only_their_npc_face(bool keepCopy)
    {
        var r = new PosingRig();
        r.Ctl.SelectExpression(Face(r, 1003));
        r.Select(2);
        r.Ctl.SelectExpression(Face(r, 2013));
        r.Target(2).State = PoseTargetState.Ready;
        if (keepCopy) r.Ctl.ResetPose();
        else r.Ctl.ResetPerson();
        Assert.Null(r.Ctl.State.Expression);
        r.Select(1);
        Assert.Equal(1003, r.Ctl.State.Expression!.Id);
        r.Ctl.ForgetPoses();   // Reset scene
        Assert.Null(r.Ctl.State.Expression);
    }

    [Fact]
    public void A_released_person_forgets_the_face()
    {
        var r = new PosingRig();
        r.Ctl.SelectExpression(Face(r, 2013));
        r.Posing.ResetAll();
        r.Ctl.OnPosingChanged();
        Assert.Null(r.Ctl.State.Expression);
    }
}
