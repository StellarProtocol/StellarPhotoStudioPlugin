using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Motion fixes" child window (experiment.motionfixes) — approved addendum MOTION FIXES 2026-11-18, widened 420 → 500 px
// by addendum EXACT FRAME + 60 FPS chip 2026-11-19. Opened from the STAGE "Motion fixes…" pill centred on the Motion
// Player and in front (WindowCenterer.OpenCentred, house rule).
// Structure follows the Clone player window (MotionStudio.CloneWindow.cs / CloneRows.cs):
//   ToolHeader       40 px accent tile + pre-drawn gear glyph (tools/icons/gen-gear-icon.py), "Motion fixes",
//                    status "N T-pose · M at 60 FPS"
//   MOTION FILES     "only change what looks wrong": column labels row [T-pose][60 FPS] over the chips, then a VirtualList
//                    of 28 px tiles + 2 px gap, 5 rows of height, scrolls past 5 — motion AND camera files, by name.
//                    Row = name (ellipsized; + blue CAMERA tag for a camera file) · muted length (at the file's rate) ·
//                    T-pose 64×24 chip (blank for a camera file) · 60 FPS 64×24 chip · 58 px status slot ("converting
//                    NN%" / green "✓ applied" + ~1 s green row flash / red "can't read"). 60 FPS: MotionStudio.Fps.cs.
//   ARM ANGLE        "for every T-pose motion": [Tilt arms down | round-knob slider 0–90° | "40°" | round "?"] — the "?"
//                    opens the house help popover (MotionStudio.FixesTip.cs).
// State + re-conversion: MotionStudio.Fixes.cs.
//
// "converting NN%" doesn't fit the 58 px slot on one line at any readable size (~80 px at 11 px), so while converting the
// slot stacks "converting" over "NN%" (10 px, right-aligned) — same slot, same row height (the 28 px strut rides in the
// length cell, so the row never changes height when the slot swaps its content).
//
// Performance: no per-frame work. The header line and the merged file list are rebuilt by the 10 Hz tick only while shown
// and only when the counts / source lists change; every row Func reads cached strings / fields (pool rows cache their
// MpfRow by file reference).
internal sealed partial class MotionStudio
{
    private const float MpfW = 500f;
    private const float MpfInnerW = MpfW - 24f - 20f;   // 456: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    private const float MpfRowH = 28f, MpfRowGap = 2f, MpfRowPitch = MpfRowH + MpfRowGap;
    private const int   MpfRows = 5, MpfPool = MpfRows + 3;
    private const float MpfListH = MpfRows * MpfRowPitch - MpfRowGap;   // 148: ends flush with a tile
    private const float MpfTilePadX = 8f, MpfLenW = 48f, MpfChipW = 64f, MpfChipH = 24f, MpfStatusW = 58f;
    private const float MpfAngleLabelW = 104f, MpfAngleValueW = 36f, MpfHelpSize = 24f;
    private const float MpfChipOnWash = 0.22f, MpfChipOffWash = 0.15f, MpfChipHoverWash = 0.12f;
    private const string MpfEmptyMsg = "No motion files yet · press Open folder and add .vmd files";
    // Column labels: right of the 60 FPS column = gap + status slot + tile padding + the list's 9 px scrollbar lane
    // (WindowBuilder.BuildScrollViewport insets the viewport always — see MotionStudio.StagePanel.cs).
    private const float MpfColTailW = MpRowGap + MpfStatusW + MpfTilePadX + MpScrollLane;
    private const float MpfTagW = 58f, MpfTagH = 16f;
    private static readonly ColorRgba MpfCameraBlue = Rgb(0x6cb4ff);

    private IWindowControl? _mpfWindow;
    private WindowCenterer _mpfCenterer = null!;
    private string _mpfStatus = "";
    private long _mpfStatusKey = -1;
    private int _mpfOffset;

    // Pool-slot caches: the file a slot showed last, its MpfRow, and its chip hover (reset when the slot shows another file).
    private readonly MpFile?[] _mpfSlotFile = new MpFile?[MpfPool];
    private readonly MpfRow?[] _mpfSlotRow = new MpfRow?[MpfPool];
    private readonly bool[] _mpfChipHover = new bool[MpfPool], _mpfFpsHover = new bool[MpfPool];

    // MOTION FILES list = the dancer motions + the camera files, by name; rebuilt when either source list changes.
    private readonly List<MpFile> _mpfList = new();
    private List<MpFile>? _mpfSrcMotions, _mpfSrcCams;
    private int _mpfSrcN = -1;

    private static readonly string[] MpfDegText = BuildDegText();
    private static string[] BuildDegText()
    {
        var a = new string[(int)MpfAngleMax + 1];
        for (int i = 0; i < a.Length; i++) a[i] = i.ToString(CultureInfo.InvariantCulture) + "°";
        return a;
    }

    private void InitMpFixesWindow()
    {
        _mpfWindow = RegisterWindow("photostudio.motionstudio.motionfixes", "Motion fixes", 30, BuildMpfRoot(), MpfW, MpInWorld);
        _mpfCenterer = new WindowCenterer(_services.Framework, _mpfWindow, WindowCenterer.CentreOf(_mpWindow));
        InitMpfTip();   // help popover window (MotionStudio.FixesTip.cs)
    }

    // STAGE "Motion fixes…": fresh folder listing, then show → front → centre on the Motion Player (house open).
    private void OpenMotionFixes()
    {
        MpRefresh();
        MpfUiTick();
        _mpfCenterer.OpenCentred();
    }

    private void CloseMotionFixes()
    {
        try { _mpfCenterer?.Stop(); } catch { }
        _mpfWindow?.SetVisible(false);
        MpfCloseTipOf(0, 0);   // the help popover, if it shows ARM ANGLE
    }

    // 10 Hz while shown (and on open): the merged list + the header line, each rebuilt only when it changed.
    private void MpfUiTick()
    {
        MpfListSync();
        int n = 0, m = 0;
        foreach (var f in _mpfList)
        {
            if (f.Fps == 60) m++;
            if (f.Last != MpCameraFile && _mpfRows.TryGetValue(f.Name, out var r) && r.On) n++;
        }
        long key = ((long)n << 32) | (uint)m;
        if (key == _mpfStatusKey) return;
        _mpfStatusKey = key;
        var inv = CultureInfo.InvariantCulture;
        _mpfStatus = $"{n.ToString(inv)} T-pose · {m.ToString(inv)} at 60 FPS";
    }

    private void MpfListSync()
    {
        int n = _mpFiles.Count + _mpCamFiles.Count;
        if (ReferenceEquals(_mpfSrcMotions, _mpFiles) && ReferenceEquals(_mpfSrcCams, _mpCamFiles) && n == _mpfSrcN) return;
        _mpfSrcMotions = _mpFiles; _mpfSrcCams = _mpCamFiles; _mpfSrcN = n;
        _mpfList.Clear();
        _mpfList.AddRange(_mpFiles);
        _mpfList.AddRange(_mpCamFiles);
        _mpfList.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    // ── header art: the pre-drawn gear for the live canvas scale (same picker as the Motion Player's) ─────────────
    private float _mpfIconScale = -1f;
    private byte[]? _mpfIconPicked;

    private byte[]? MpfIconPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpfIconScale && _mpfIconPicked != null) return _mpfIconPicked;
        _mpfIconScale = scale;
        float want = ToolGlyphSize * scale;
        int pick = MpIconSizes.Length - 1;
        for (int i = 0; i < MpIconSizes.Length; i++) if (MpIconSizes[i] >= want - 0.05f) { pick = i; break; }
        return _mpfIconPicked = CachedPng("gear-" + MpIconFiles[pick] + ".png") ?? _mpfIconPicked;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildMpfRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(AccentIconBox(MpfIconPng, ToolIconSize, ToolGlyphSize), "Motion fixes",
            new TextElement(() => _mpfStatus, Color: () => MutedColor(), NoWrap: true) { Ellipsize = true }),
        SectionPanel(() => "Motion files", () => "only change what looks wrong", MpfColumnLabels(), MpfListBody()),
        SectionPanel(() => "Arm angle", () => "for every T-pose motion",
            new RowElement(new HudElement[]
            {
                new CellElement(new TextElement(() => "Tilt arms down", Color: () => MutedColor(), NoWrap: true), Width: MpfAngleLabelW),
                new CellElement(new SliderElement(() => _mpfAngleUi, MpfSetAngleUi, 0f, MpfAngleMax)
                    { SquareHandle = true, HandleSize = 14f }, Weight: 1f),
                new CellElement(new TextElement(() => MpfDegText[(int)Math.Clamp(_mpfAngleUi, 0f, MpfAngleMax)],
                    Color: () => TextColor(), Width: MpfAngleValueW, Align: TextAlign.Right, NoWrap: true), Width: MpfAngleValueW),
                MpfHelpButton(),   // MotionStudio.FixesTip.cs
            }, Gap: MpRowGap)),
    }, Gap: 8f);

    // [T-pose][60 FPS] over the two chip columns (right-aligned; the tail = status slot + tile padding + scroll lane).
    private HudElement MpfColumnLabels() => new RowElement(new HudElement[]
    {
        new SpacerElement(0f),   // flexible
        new CellElement(new TextElement(() => "T-pose", Color: () => MutedColor(), Width: MpfChipW, Align: TextAlign.Center,
            NoWrap: true, FontSize: 11), Width: MpfChipW),
        new CellElement(new TextElement(() => "60 FPS", Color: () => MutedColor(), Width: MpfChipW, Align: TextAlign.Center,
            NoWrap: true, FontSize: 11), Width: MpfChipW),
        new SpacerElement(MpfColTailW - MpRowGap, 1f),   // the row's own gap supplies the first MpRowGap
    }, Gap: MpRowGap);

    private HudElement MpfListBody()
    {
        var pool = new HudElement[MpfPool];
        for (int i = 0; i < pool.Length; i++) pool[i] = MpfRowEl(i);
        return new ConditionalElement(() => _mpfList.Count > 0,
            new VirtualListElement(Count: () => _mpfList.Count, RowHeight: MpfRowPitch, Pool: pool,
                OnWindow: first => _mpfOffset = first, Height: MpfListH),
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MpfListH),   // the list's height
                new TextElement(() => MpfEmptyMsg, Color: () => MutedColor(), Width: MpfInnerW - 20f, Align: TextAlign.Center,
                    NoWrap: true) { Ellipsize = true },
            }, Gap: 0.01f, Justify: RowJustify.Center));
    }

    // ── per-row state (pool slot i) ───────────────────────────────────────────────────────────────────────────────
    private MpFile? MpfFileAt(int i)
    {
        int k = _mpfOffset + i;
        return k >= 0 && k < _mpfList.Count ? _mpfList[k] : null;
    }

    private bool MpfIsCamera(int i) => MpfFileAt(i)?.Last == MpCameraFile;

    // The slot's MpfRow; the dictionary is only consulted when the slot shows another file (scroll / re-list).
    private MpfRow? MpfRowAt(int i)
    {
        var f = MpfFileAt(i);
        if (f != _mpfSlotFile[i])
        {
            _mpfSlotFile[i] = f;
            _mpfSlotRow[i] = f == null ? null : MpfRowFor(f.Name);
            _mpfChipHover[i] = _mpfFpsHover[i] = false;
        }
        return _mpfSlotRow[i];
    }

    private bool MpfRowOn(int i) => MpfRowAt(i)?.On == true;

    private void MpfToggleRow(int i)
    {
        if (MpfRowAt(i) is { } r && !MpfIsCamera(i)) MpfSetOn(r, !r.On);
    }

    private bool MpfRowFps60(int i) => MpfFileAt(i)?.Fps == 60;

    private void MpfToggleFps(int i)
    {
        if (MpfRowAt(i) is { } r) MpfSetFps60(r, !MpfRowFps60(i));   // MotionStudio.Fps.cs
    }

    private bool MpfRowBusy(int i) => MpfRowAt(i) is { State: MpfState.Queued or MpfState.Converting };

    private string MpfRowPct(int i)
    {
        var r = MpfRowAt(i);
        int p = r?.State == MpfState.Converting && r.Job is { } j ? (int)(Math.Clamp(j.Frac, 0f, 1f) * 100f) : 0;
        return MpPctText[Math.Clamp(p, 0, 100)];
    }

    private bool MpfRowApplied(int i, float within) =>
        MpfRowAt(i) is { State: MpfState.Applied } r && MpNow - r.At < within;

    private bool MpfRowBad(int i) => MpfRowAt(i)?.State == MpfState.Failed || MpfFileAt(i)?.Last == MpBad;

    private string MpfRowStatus(int i) => MpfRowBad(i) ? "can't read" : MpfRowApplied(i, MpfAppliedSec) ? "✓ applied" : "";

    private ColorRgba MpfRowStatusColor(int i) => MpfRowBad(i) ? ErrorText : StatusOn;

    private ColorRgba MpfRowFill(int i) =>
        MpfRowApplied(i, MpfFlashSec) ? Over(StatusOn with { A = 0.22f }, TileColor()) : TileColor();

    // Pool element = Column[28 px tile, 2 px spacer] (house R15: the VirtualList slot stretches its child, so the gap must
    // be part of the element). Fixed cells: the weighted name takes what the length / chip / status leave.
    private HudElement MpfRowEl(int i) => new ColumnElement(new HudElement[]
    {
        new BubbleElement(new RowElement(new HudElement[]
        {
            new CellElement(new ConditionalElement(() => MpfIsCamera(i),
                new RowElement(new HudElement[]
                {
                    new CellElement(MpfNameText(i), Weight: 1f),
                    new CellElement(MpfCameraTag(), Width: MpfTagW),
                }, Gap: MpRowGap),
                MpfNameText(i)), Weight: 1f),
            new CellElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MpfRowH),   // the row's height strut (the status slot swaps 1 ↔ 2 lines)
                new TextElement(() => MpfFileAt(i)?.LenText ?? "", Color: () => MutedColor(), Width: MpfLenW,
                    Align: TextAlign.Right, NoWrap: true),
            }, Gap: 0.01f), Width: MpfLenW),
            new CellElement(new ConditionalElement(() => MpfIsCamera(i),
                new SpacerElement(MpfChipW, MpfChipH),   // camera file: no T-pose
                MpfChip(i, () => MpfRowOn(i), () => MpfToggleRow(i), _mpfChipHover)), Width: MpfChipW),
            MpfChip(i, () => MpfRowFps60(i), () => MpfToggleFps(i), _mpfFpsHover),
            new CellElement(new ConditionalElement(() => MpfRowBusy(i),
                new ColumnElement(new HudElement[]
                {
                    new TextElement(() => "converting", Color: () => MutedColor(), Width: MpfStatusW, Align: TextAlign.Right,
                        NoWrap: true, FontSize: 10),
                    new TextElement(() => MpfRowPct(i), Color: () => MutedColor(), Width: MpfStatusW, Align: TextAlign.Right,
                        NoWrap: true, FontSize: 10),
                }, Gap: 0.01f),
                new TextElement(() => MpfRowStatus(i), Color: () => MpfRowStatusColor(i), Width: MpfStatusW,
                    Align: TextAlign.Right, NoWrap: true, FontSize: 11)), Width: MpfStatusW),
        }, Gap: MpRowGap))
        {
            FillColorFn = () => MpfRowFill(i), CornerRadius = 6f, PaddingX = MpfTilePadX, PaddingY = 0f,
        },
        new SpacerElement(0f, MpfRowGap),
    }, Gap: 0.01f);

    private HudElement MpfNameText(int i) =>
        new TextElement(() => MpfFileAt(i)?.Name ?? "", Color: () => TextColor(), NoWrap: true) { Ellipsize = true };

    // Blue CAMERA tag (camera files: listed here for their 60 FPS chip only). Fixed cell + MaxWidth (KB: a Bubble whose
    // width is not pinned caps itself at 100 px / its label).
    private HudElement MpfCameraTag() => new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MpfTagH),   // height strut
            new TextElement(() => "CAMERA", Color: () => MpfCameraBlue, Width: MpfTagW - 8f, Align: TextAlign.Center,
                NoWrap: true, FontSize: 10) { Bold = true, CenterCaps = true },
        }, Gap: 0.01f, Justify: RowJustify.Center))
    {
        FillColorFn = () => Over(MpfCameraBlue with { A = 0.18f }, TileColor()), CornerRadius = RoundRadius(MpfTagH),
        PaddingX = 4f, PaddingY = 0f, MaxWidth = MpfTagW,
    };

    // ── On/Off chip (KB Stellar-Design-Language "Clickable on/off chip", 64×24 in both states) ─────────────────────
    // ONE fixed 64 px cell → a Conditional swapping two COMPLETE chips (on = bold green on a 22 % green wash, off = muted
    // on a 15 % muted wash), each Bubble{r11, MaxWidth 64} → Selectable{Bare} → Row[24 px strut, label], sharing the slot's
    // hover flag (+12 % wash). The wash is laid over the TILE so it reads on the row. Used for T-pose and 60 FPS alike.
    private HudElement MpfChip(int i, Func<bool> on, Action click, bool[] hover) => new CellElement(new ConditionalElement(on,
        MpfChipShell(i, new TextElement(() => "On", Color: () => StatusOn, Width: MpfChipW, Align: TextAlign.Center,
                NoWrap: true, FontSize: 13) { Bold = true, CenterCaps = true },
            () => Over(StatusOn with { A = MpfChipOnWash + (hover[i] ? MpfChipHoverWash : 0f) }, TileColor()), click, hover),
        MpfChipShell(i, new TextElement(() => "Off", Color: () => MutedColor(), Width: MpfChipW, Align: TextAlign.Center,
                NoWrap: true) { CenterCaps = true },
            () => Over(MutedColor() with { A = MpfChipOffWash + (hover[i] ? MpfChipHoverWash : 0f) }, TileColor()), click, hover)),
        Width: MpfChipW);

    private HudElement MpfChipShell(int i, HudElement label, Func<ColorRgba> fill, Action click, bool[] hover) =>
        new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MpfChipH),   // width 0 + height > 0 = a non-flexible height strut
                label,
            }, Gap: 0.01f, Justify: RowJustify.Center),
            OnClick: click) { Bare = true, OnHover = over => hover[i] = over })
        {
            FillColorFn = () => fill(), CornerRadius = RoundRadius(MpfChipH), PaddingX = 0f, PaddingY = 0f, MaxWidth = MpfChipW,
        };
}
