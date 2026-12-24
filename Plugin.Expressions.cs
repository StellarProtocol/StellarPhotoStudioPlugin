using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.FreeCam;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// Pose › EXPRESSION (approved prototype ps-expression-list.html, 2026-12-24): ‹ [picker pill] › Hold ?, and under it the same
// list as the poses (Plugin.Emotes.cs) — search, [All | Mine | NPC], ★ favourites, 8 rows — with "None" as the first row.
// Rows and the ‹ › order: Posing/ExpressionFilter.cs (tested). All = every player expression, unlocked or not; NPC = the
// photo partners' faces (both fw 2.42 IPosing.AllExpressions); Mine = IPosing.Expressions. Faces are local: nothing is sent.
public sealed partial class Plugin
{
    private string _exprQuery = "";
    private List<ExpressionInfo?> _exprView = new();   // a null row is "None"
    private bool _exprListOpen, _exprDirty = true, _exprScrollReset;
    private int _exprFirst;
    private readonly HashSet<int> _ownedExpressions = new();
    // IPosing has no "expressions changed" event: the framework hands out a new list instance once it could read one, so the
    // instances the view was built from are the cheap "still current" test (two property reads, no allocation).
    private IReadOnlyList<ExpressionInfo>? _exprAllSeen, _exprMineSeen;

    private HudElement ExpressionPanel() => SectionPanel("pz.sub.expression", null, new HudElement[]
    {
        new RowElement(new HudElement[]
        {
            IconButton("‹", () => _posingCtl.CycleExpression(ExpressionView(), -1), enabled: PoseEnabled),
            new CellElement(PickerPill(ExpressionLabel, () => _exprListOpen && PoseEnabled(), ToggleExpressionList, PoseEnabled), Weight: 1f),
            IconButton("›", () => _posingCtl.CycleExpression(ExpressionView(), 1), enabled: PoseEnabled),
            Chip(() => _posingCtl.State.Hold, _ => _posingCtl.ToggleHold(), HoldChip, PoseEnabled),
            HelpButton(new HelpKeys("pz.sub.expression", "pz.help.expression", SecPose)),
        }, Gap: RowGap),
        new ConditionalElement(() => _exprListOpen && PoseEnabled(), ExpressionList()),
    });

    private string ExpressionLabel() => _posingCtl.State.Expression?.Name ?? T("pz.expression.none");

    private void ToggleExpressionList()
    {
        _exprListOpen = !_exprListOpen;
        if (_exprListOpen) _poseListOpen = false;   // one list open at a time (TogglePoseList does the reverse)
    }

    private HudElement ExpressionList() => new ColumnElement(new HudElement[]
    {
        PickListBar(new PickListBarSpec(() => _exprQuery, SetExpressionQuery, "pz.searchExpr",
            () => _fcSettings.ExpressionFilter, SetExpressionFilter)),
        new ConditionalElement(() => ExpressionView().Count > 0,
            new VirtualListElement(() => ExpressionView().Count, ListRowPitch, BuildPickListPool(ExpressionRow), first => _exprFirst = first,
                Height: ListHeight(PickListRows)) { ResetScroll = TakeExpressionScrollReset },
            NoteLine(() => T(ExpressionFilter.SourceEmpty(_fcSettings.ExpressionFilter, _posingCtl.AllExpressions, _posingCtl.Expressions)
                ? "pz.expression.empty" : "pz.noMatch"))),
    }, Gap: 6f);

    private HudElement ExpressionRow(int slot) => PickListRow(new PickListRowSpec(
        Name: () => !HasExpressionRow(slot) ? "" : ExpressionAt(slot)?.Name ?? T("pz.expression.none"),
        Favourite: () => ExpressionAt(slot) is { } e ? _fcSettings.IsExpressionFavourite(e.Id) : null,   // "None" has no star
        ToggleStar: () => ToggleExpressionFavouriteAt(slot),
        Pick: () => PickExpressionAt(slot),
        NotOwned: () => ExpressionFilter.ShowsNotOwned(_fcSettings.ExpressionFilter, ExpressionAt(slot), _ownedExpressions),
        Selected: () => HasExpressionRow(slot) && ExpressionAt(slot)?.Id == _posingCtl.State.Expression?.Id));

    private bool HasExpressionRow(int slot) => (uint)(_exprFirst + slot) < (uint)ExpressionView().Count;

    /// <summary>The expression a visible row shows; null for "None" and for a slot past the end (<see cref="HasExpressionRow"/>).</summary>
    private ExpressionInfo? ExpressionAt(int slot) => HasExpressionRow(slot) ? _exprView[_exprFirst + slot] : null;

    private List<ExpressionInfo?> ExpressionView()
    {
        var all = _posingCtl.AllExpressions;
        var mine = _posingCtl.Expressions;
        if (!_exprDirty && ReferenceEquals(all, _exprAllSeen) && ReferenceEquals(mine, _exprMineSeen)) return _exprView;
        if (!ReferenceEquals(mine, _exprMineSeen)) ExpressionFilter.FillOwned(_ownedExpressions, mine);
        _exprAllSeen = all;
        _exprMineSeen = mine;
        _exprView = ExpressionFilter.Rows(_fcSettings.ExpressionFilter, all, mine, _exprQuery, _fcSettings.ExpressionFavourites);
        _exprDirty = false;
        return _exprView;
    }

    private void SetExpressionFilter(PoseSource source)
    {
        if (source == _fcSettings.ExpressionFilter) return;
        _fcSettings.SetExpressionFilter(source);
        _exprDirty = _exprScrollReset = true;
    }

    private void SetExpressionQuery(string q)
    {
        if (q == _exprQuery) return;
        _exprQuery = q;
        _exprDirty = _exprScrollReset = true;
    }

    private bool TakeExpressionScrollReset()
    {
        var reset = _exprScrollReset;
        _exprScrollReset = false;
        return reset;
    }

    private void ToggleExpressionFavouriteAt(int slot)
    {
        if (ExpressionAt(slot) is not { } e) return;
        _fcSettings.ToggleExpressionFavourite(e.Id);
        _exprDirty = true;
    }

    private void PickExpressionAt(int slot)
    {
        if (!HasExpressionRow(slot)) return;
        _posingCtl.SelectExpression(ExpressionAt(slot));
        _exprListOpen = false;
    }
}
