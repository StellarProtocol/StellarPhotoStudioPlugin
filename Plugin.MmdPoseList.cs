using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;
using static Stellar.PhotoStudio.StyleMath;

namespace Stellar.PhotoStudio;

// POSE panel "MMD files" UI (approved prototype _scratch\prototypes\ps-mmd-pose.html): the [Game | MMD files] switch + "?"
// on top of the POSE panel, the pose-file list under the picker pill (search, one muted header per sub-folder, rows
// [★][name][VPD / VMD · N frames tag], the worn file highlighted), the Moment readout "frame N" and the
// [Open folder] [Refresh] row. Game = today's list, unchanged (Plugin.Emotes.cs). Logic: Plugin.MmdPose.cs.
public sealed partial class Plugin
{
    // Both labels fit the longest locale ("MMD files" / "Mga MMD file") with room: the track reaches across the row like the
    // prototype's flex:1 switch (a Segmented's options are fixed width — StyleMath.SegmentTrackWidth = 402 px).
    private static readonly float[] PoseSourceSegW = { 180f, 180f };
    private const float MmdTagH = 18f;
    private static readonly ColorRgba MmdVpdBlue = new(0x9c / 255f, 0xc8 / 255f, 1f, 1f);   // prototype .tag.v
    private string _mmdQuery = "";
    private List<PoseRow> _mmdView = new();
    private bool _mmdViewDirty = true;
    private bool _mmdScrollReset;
    private int _mmdFirst;

    // [Game | MMD files] ………… [?] — the "?" explains the list the switch shows.
    private HudElement PoseSourceRow() => new RowElement(new HudElement[]
    {
        Segmented(new[] { "pz.src.game", "pz.src.mmd" }, PoseSourceSegW, () => _mmdSettings.MmdSource ? 1 : 0,
            i => SetPoseSource(i == 1), PoseEnabled),
        new CellElement(new SpacerElement(0f, PillH), Weight: 1f),
        new ConditionalElement(() => _mmdSettings.MmdSource,
            HelpButton(new HelpKeys("pz.src.mmd", "pz.help.mmd", SecPose, "fc.group.pose")),
            HelpButton(new HelpKeys("fc.group.pose", "fc.help.pose", SecPose))),
    }, Gap: RowGap);

    private void SetPoseSource(bool mmd)
    {
        _mmdSettings.SetMmdSource(mmd);
        if (mmd) MmdRescan();
        _panelWin.MarkDirty();
    }

    private void TogglePoseList()
    {
        _poseListOpen = !_poseListOpen;
        if (_poseListOpen) _exprListOpen = false;   // one list open at a time (Plugin.Expressions.cs)
        if (_poseListOpen && _mmdSettings.MmdSource) MmdRescan();   // new / changed files show up on every open (worker)
    }

    private HudElement MmdPoseList() => new ColumnElement(new HudElement[]
    {
        new RowElement(new HudElement[]
        {
            new CellElement(new InputElement(() => _mmdQuery, SetMmdQuery, Width: PoseSearchMinW, OnChange: SetMmdQuery)
                { Placeholder = Loc("pz.mmd.search") }, Weight: 1f),
        }, Gap: RowGap),
        new ConditionalElement(() => MmdView().Count > 0,
            new VirtualListElement(() => MmdView().Count, ListRowPitch, BuildMmdPool(), first => _mmdFirst = first,
                Height: ListHeight(PickListRows)) { ResetScroll = TakeMmdScrollReset },
            NoteLine(() => _mmdScanning && _mmdFiles.Count == 0 ? "" : _mmdFiles.Count == 0 ? T("pz.mmd.empty") : T("pz.noMatch"))),
    }, Gap: 6f);

    // [Open folder] [Refresh], right-aligned (prototype).
    private HudElement MmdFolderRow() => new RowElement(new HudElement[]
    {
        new CellElement(new SpacerElement(0f, PillH), Weight: 1f),
        Pill(PillKind.Neutral, "ps.cap.openFolder", OpenPoseFolder),
        Pill(PillKind.Neutral, "pz.mmd.refresh", () => { MmdRescan(); _panelWin.MarkDirty(); }),
    }, Gap: RowGap);

    private HudElement[] BuildMmdPool()
    {
        var pool = new HudElement[PickListPool];
        for (var i = 0; i < pool.Length; i++) pool[i] = MmdRow(i);
        return pool;
    }

    // A header slot (muted bold caps on the list's own background) or a file tile.
    private HudElement MmdRow(int slot) => new ConditionalElement(() => MmdRowAt(slot) is { File: null },
        ListSlot(new RowElement(new HudElement[]
        {
            new SpacerElement(8f, ListTileH),
            new CellElement(new TextElement(() => MmdRowAt(slot)?.Header ?? "", Color: () => MutedColor(), NoWrap: true, FontSize: 11)
                { Bold = true, Ellipsize = true }, Weight: 1f),
        }, Gap: 0.01f)),
        MmdFileRow(slot));

    // [★ / ☆] [name — clicks to pose] [tag]. Same tile, star and selection as the game list (Plugin.Emotes.cs).
    private HudElement MmdFileRow(int slot)
    {
        var tag = new Cached<(int Frames, PoseFileKind Kind, string Lang)>(k => MmdTagText(k.Frames, k.Kind));
        string Tag() => MmdFileAt(slot) is { } f ? tag.Get((f.Frames, f.Kind, T("pz.mmd.tag.frames"))) : "";
        ColorRgba TagColor() => MmdFileAt(slot) is { Usable: false } ? MutedColor()
                              : MmdFileAt(slot)?.Kind == PoseFileKind.Vpd ? MmdVpdBlue : AccentColor();
        var tagText = new ContrastCache();
        return ListSlot(ListTile(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, ListTileH),
            new SelectableElement(new TextElement(() => MmdFavAt(slot) ? "★" : "☆",
                Color: () => MmdFavAt(slot) ? CautionColor() : MutedColor(), Width: 22f, Align: TextAlign.Center, NoWrap: true),
                OnClick: () => ToggleMmdFavourite(slot)) { Bare = true },
            new CellElement(new SelectableElement(new TextElement(() => MmdFileAt(slot)?.Name ?? "",
                    Color: () => MmdFileAt(slot) is { Usable: true } && MmdCanPick() ? TextColor() : MutedColor(), NoWrap: true)
                { Ellipsize = true }, OnClick: () => { if (MmdFileAt(slot) is { } f) PickPoseFile(f); }) { Bare = true }, Weight: 1f),
            new ConditionalElement(() => Tag().Length > 0, new BubbleElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, MmdTagH),
                    new TextElement(Tag, Color: () => tagText.Get(TagColor(), Over(TagColor() with { A = ChipWashAlpha }, TileColor()), ChipMinContrast),
                        NoWrap: true, FontSize: 11) { Bold = true },
                }, Gap: 0.01f, Justify: RowJustify.Center))
            {
                FillColorFn = () => Over(TagColor() with { A = ChipWashAlpha }, TileColor()), CornerRadius = RoundRadius(MmdTagH),
                PaddingX = 7f, PaddingY = 0f,
            }),
            new SpacerElement(4f, ListTileH),
        }, Gap: 4f), selected: () => MmdFileAt(slot) is { } f && _posingCtl.State.Mmd?.Path == f.Path));
    }

    // "VPD" · "VMD · 1 frame" · "VMD · 48 frames" · "Unreadable"; "" while the scan hasn't read it. Built once per change.
    private string MmdTagText(int frames, PoseFileKind kind)
    {
        if (frames == PoseFile.Unread) return "";
        if (frames < 0) return T("pz.mmd.tag.bad");
        if (kind == PoseFileKind.Vpd) return T("pz.mmd.tag.vpd");
        return _loc.TFormat(frames == 1 ? "pz.mmd.tag.frame" : "pz.mmd.tag.frames", frames);
    }

    private PoseRow? MmdRowAt(int slot)
    {
        var view = MmdView();
        var i = _mmdFirst + slot;
        return i >= 0 && i < view.Count ? view[i] : null;
    }

    private PoseFile? MmdFileAt(int slot) => MmdRowAt(slot)?.File;

    private bool MmdFavAt(int slot) => MmdFileAt(slot) is { } f && _mmdSettings.IsFavourite(f.Rel);

    private List<PoseRow> MmdView()
    {
        if (!_mmdViewDirty) return _mmdView;
        _mmdView = PoseFiles.View(_mmdFiles, _mmdQuery, _mmdSettings.IsFavourite);
        if (PoseFiles.FileCount(_mmdView) == 0) _mmdView.Clear();   // no lone headers: the empty / no-match line shows
        _mmdViewDirty = false;
        return _mmdView;
    }

    private void SetMmdQuery(string q)
    {
        if (q == _mmdQuery) return;
        _mmdQuery = q;
        _mmdViewDirty = true;
        _mmdScrollReset = true;
    }

    private bool TakeMmdScrollReset()
    {
        var reset = _mmdScrollReset;
        _mmdScrollReset = false;
        return reset;
    }

    private void ToggleMmdFavourite(int slot)
    {
        if (MmdFileAt(slot) is not { } f) return;
        _mmdSettings.ToggleFavourite(f.Rel);
        _mmdViewDirty = true;
    }

    // ── the POSE panel's shared controls, routed by what the person wears ─────────────────────────────────────────
    private PersonUiState PoseState => _posingCtl.State;
    private bool PoseIsFile => _posingCtl.State.Mmd is not null;
    private bool PoseCanPlay() => HasPose() && (PoseState.Mmd is not { } f || f.Animated);
    private bool PoseCanRestart() => HasPose() && (PoseState.Mmd is { } f ? f.Animated : _posingCtl.CanRestart);

    private void PoseTogglePlay()
    {
        if (PoseIsFile) MmdTogglePlay();
        else _posingCtl.TogglePlay();
    }

    private void PoseRestart()
    {
        if (PoseIsFile) MmdRestart();
        else _posingCtl.Restart();
    }

    private float PoseMomentGet() => PoseState is { Mmd: not null } s ? MmdMoment(s) : PoseState.Moment;

    private void PoseMomentSet(float v)
    {
        if (PoseIsFile) MmdSetMoment(v);
        else _posingCtl.SetMoment(v);
    }

    // "frame 23" for a pose file, "40%" for a game pose; rebuilt only when the shown number (or the language) changes.
    private Func<string> PoseMomentText()
    {
        var cache = new Cached<(int Value, bool File, string Fmt)>(k =>
            k.File ? _loc.TFormat("pz.mmd.frame", k.Value) : _loc.TFormat("pz.unit.percent", k.Value));
        return () =>
        {
            var s = PoseState;
            return s.Mmd is { } f
                ? cache.Get((PoseFrames.FrameOf(MmdMoment(s), f.Frames), true, T("pz.mmd.frame")))
                : cache.Get(((int)MathF.Round(s.Moment * 100f), false, T("pz.unit.percent")));
        };
    }
}
