using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.FreeCam;

namespace Stellar.PhotoStudio;

// The Pose section's pose list (the 1.1 Pose list — search, [All | Mine | NPC] filter, ★ favourites, a virtual list; filter
// in FreeCam/EmoteFilter.cs, tested). Rows are house list tiles: [★ / ☆] [name] [not owned], the current pose highlighted
// (approved prototype "photostudio-all-poses" option A). The bar, the row and the pool (PickList…) are shared with the
// Expression list (Plugin.Expressions.cs), which looks the same.
public sealed partial class Plugin
{
    private const int PickListPool = 10;     // 8 visible rows + margin for a part-scrolled row
    private const int PickListRows = 8;
    private static readonly string[] PoseFilterKeys = { "ps.pose.filter.all", "ps.pose.filter.mine", "ps.pose.filter.npc" };
    private static readonly float[] PoseFilterSegW = { 44f, 56f, 40f };
    private const float PoseSearchMinW = 180f;   // the cell stretches it; leaves room for the label and the filter

    private string _emoteQuery = "";
    private List<EmoteInfo> _emoteView = new();
    private bool _emoteListDirty = true;
    private bool _emoteScrollReset;
    private int _emoteFirst;
    // Unlocked ids for the "not owned" marks: refilled when the emote lists change (_onEmotesChanged), never per row.
    private readonly HashSet<int> _ownedEmotes = new();
    private bool _ownedDirty = true;

    private HudElement PoseList() => new ColumnElement(new HudElement[]
    {
        PickListBar(new PickListBarSpec(() => _emoteQuery, SetEmoteQuery, "ps.pose.searchHint", () => _fcSettings.PoseFilter, SetPoseFilter)),
        new ConditionalElement(() => EmoteView().Count > 0,
            new VirtualListElement(() => EmoteView().Count, ListRowPitch, BuildPickListPool(EmoteRow), first => _emoteFirst = first,
                Height: ListHeight(PickListRows)) { ResetScroll = TakeEmoteScrollReset },
            NoteLine(() => EmoteFilter.SourceEmpty(_fcSettings.PoseFilter, _services.Emotes.All, _services.Emotes.Unlocked)
                ? T("fc.pose.none") : T("fc.pose.empty"))),
    }, Gap: 6f);

    private sealed record PickListBarSpec(Func<string> Query, Action<string> SetQuery, string HintKey, Func<PoseSource> Filter,
        Action<PoseSource> SetFilter);

    /// <summary>[Search] [input] [All | Mine | NPC] above a pick list.</summary>
    private HudElement PickListBar(PickListBarSpec s) => new RowElement(new HudElement[]
    {
        RowLabel("fc.search", null, RowLabelW),
        new CellElement(new InputElement(s.Query, s.SetQuery, Width: PoseSearchMinW, OnChange: s.SetQuery)
            { Placeholder = Loc(s.HintKey) }, Weight: 1f),
        Segmented(PoseFilterKeys, PoseFilterSegW, () => (int)s.Filter(), i => s.SetFilter((PoseSource)i)),
    }, Gap: RowGap);

    private static HudElement[] BuildPickListPool(Func<int, HudElement> row)
    {
        var pool = new HudElement[PickListPool];
        for (var i = 0; i < pool.Length; i++) pool[i] = row(i);
        return pool;
    }

    /// <summary>One pooled row, every part a lambda read on refresh. <c>Favourite</c> null = a row without a star.</summary>
    private sealed record PickListRowSpec(Func<string> Name, Func<bool?> Favourite, Action ToggleStar, Action Pick,
        Func<bool> NotOwned, Func<bool> Selected);

    // [★ amber / ☆ muted] [name, the whole rest of the row clicks to pick it] [muted "not owned", All only]. Plain-text stars
    // (they draw in the 14 px menu face; bold ★ is untrusted — KB §6).
    private HudElement PickListRow(PickListRowSpec s) => ListSlot(ListTile(new RowElement(new HudElement[]
    {
        new SpacerElement(0f, ListTileH),
        new SelectableElement(new TextElement(() => s.Favourite() switch { true => "★", false => "☆", _ => "" },
            Color: () => s.Favourite() == true ? CautionColor() : MutedColor(), Width: 22f, Align: TextAlign.Center, NoWrap: true),
            OnClick: s.ToggleStar) { Bare = true },
        new CellElement(new SelectableElement(new TextElement(s.Name, Color: () => TextColor(), NoWrap: true)
            { Ellipsize = true }, OnClick: s.Pick) { Bare = true }, Weight: 1f),
        new TextElement(() => s.NotOwned() ? T("ps.pose.notOwned") : "", Color: () => MutedColor(), Align: TextAlign.Right,
            NoWrap: true, FontSize: CaptionFont),
    }, Gap: 4f), selected: s.Selected));

    private HudElement EmoteRow(int slot) => PickListRow(new PickListRowSpec(
        Name: () => EmoteAt(slot)?.Name ?? "",
        Favourite: () => IsFavouriteAt(slot),
        ToggleStar: () => ToggleFavouriteAt(slot),
        Pick: () => PlayEmoteAt(slot),
        NotOwned: () => NotOwnedAt(slot),
        Selected: () => EmoteAt(slot) is { } e && _posingCtl.State.Action?.Id == e.Id));

    private bool IsFavouriteAt(int slot) => EmoteAt(slot) is { } e && _fcSettings.IsFavourite(e.Id);

    private bool NotOwnedAt(int slot)
    {
        if (EmoteAt(slot) is not { } e) return false;
        if (_ownedDirty)
        {
            EmoteFilter.FillOwned(_ownedEmotes, _services.Emotes.Unlocked);
            _ownedDirty = false;
        }
        return EmoteFilter.ShowsNotOwned(_fcSettings.PoseFilter, e, _ownedEmotes);
    }

    private EmoteInfo? EmoteAt(int slot)
    {
        var view = EmoteView();
        var i = _emoteFirst + slot;
        return i >= 0 && i < view.Count ? view[i] : null;
    }

    private List<EmoteInfo> EmoteView()
    {
        if (!_emoteListDirty) return _emoteView;
        _emoteView = EmoteFilter.Apply(_fcSettings.PoseFilter, _services.Emotes.All, _services.Emotes.Unlocked, _emoteQuery,
            _fcSettings.Favourites);
        _emoteListDirty = false;
        return _emoteView;
    }

    /// <summary>Unlocked or All changed (the framework re-reads both on login / zone change).</summary>
    private void OnEmotesChanged()
    {
        _emoteListDirty = true;
        _ownedDirty = true;
    }

    private void SetPoseFilter(PoseSource source)
    {
        if (source == _fcSettings.PoseFilter) return;
        _fcSettings.SetPoseFilter(source);
        _emoteListDirty = true;
        _emoteScrollReset = true;
    }

    private void SetEmoteQuery(string q)
    {
        if (q == _emoteQuery) return;
        _emoteQuery = q;
        _emoteListDirty = true;
        _emoteScrollReset = true;
    }

    private bool TakeEmoteScrollReset()
    {
        var reset = _emoteScrollReset;
        _emoteScrollReset = false;
        return reset;
    }

    private void ToggleFavouriteAt(int slot)
    {
        if (EmoteAt(slot) is not { } e) return;
        _fcSettings.ToggleFavourite(e.Id);
        _emoteListDirty = true;
    }

    /// <summary>An emote row poses the selected person (spec 2026-10-02 § 3); refusals are reported by the controller. Any
    /// pose from All plays locally (framework 2.36.0: no unlock check on posing).</summary>
    private void PlayEmoteAt(int slot)
    {
        if (EmoteAt(slot) is not { } e) return;
        // A pose file comes off first, without the idle hand-back (the game pose takes layer 0 itself); layer 0 is read
        // back 0.3 s later in case it didn't (Plugin.MmdPose.cs).
        MmdTakeOff(_posingCtl.Subject.Value, reset: false, verify: true);
        _posingCtl.Play(e);
        _poseListOpen = false;
    }
}
