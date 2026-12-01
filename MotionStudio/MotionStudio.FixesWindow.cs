using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// "Motion fixes" child window (photostudio.motionstudio.motionfixes) — redesign 2026-12-01 §7 (540 px). Opened from MORE ·
// "Motion fixes…" centred on Motion Studio and in front (WindowCenterer.OpenCentred, house rule).
//   ToolHeader     40 px accent tile + pre-drawn gear glyph, "Motion fixes", status "Song: X · N T-pose · M at 60 FPS"
//   MOTION FILES   "only change what looks wrong": Song ComboBox (one song's files at a time; "Loose files" is a choice),
//                  column labels File · Kind · T-pose · 60 FPS, then a VirtualList (5 rows of height, scrolls past 5) of
//                  the song's .vmd files in file order. Row = name (red when unreadable) · Kind pill dropdown (Dance /
//                  Face / lip / Camera / "Auto: <what the content says>" = back to automatic) · T-pose 64×24 chip (dance
//                  files only — blank for face / lip and camera) · 60 FPS 64×24 chip. A row flashes green ~1 s when its
//                  T-pose fix is re-applied (the conversion finished).
//   MOUTH          face / lip files: Open wider % + Timing frames per file (MotionStudio.MouthPanel.cs).
//   ARM ANGLE      "for every T-pose file": [Tilt arms down | round-knob slider 0–90° | "40°" | round "?"].
// Every setting is written into that song's song.json at once (MotionStudio.SongStore.cs). State + re-conversion:
// MotionStudio.Fixes.cs; Kind: MsSetKind (MotionStudio.Songs.cs).
//
// Performance: no per-frame work. The header line and the file list are rebuilt by the 10 Hz tick only while shown and
// only when the song / counts / listing change; every row Func reads cached strings / fields.
internal sealed partial class MotionStudio
{
    private const float MpfW = 540f;
    private const float MpfInnerW = MpfW - 24f - 20f;   // 496: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    private const float MpfRowH = 28f, MpfRowGap = 2f, MpfRowPitch = MpfRowH + MpfRowGap;
    private const int   MpfRows = 5, MpfPool = MpfRows + 3;
    private const float MpfListH = MpfRows * MpfRowPitch - MpfRowGap;   // 148: ends flush with a tile
    private const float MpfTilePadX = 8f, MpfKindW = 120f, MpfChipW = 64f, MpfChipH = 24f;
    private const float MpfAngleLabelW = 104f, MpfAngleValueW = 36f, MpfHelpSize = 24f;
    private const float MpfChipOnWash = 0.22f, MpfChipOffWash = 0.15f, MpfChipHoverWash = 0.12f;
    // Column labels: right of the 60 FPS column = tile padding + the list's 9 px scrollbar lane.
    private const float MpfColTailW = MpfTilePadX + MpScrollLane;
    // The File label's real column: what the row's fixed cells (kind, two chips, the tails) and its 5 gaps leave (199).
    private const float MpfFileColW = MpfInnerW - MpfTilePadX - MpfKindW - 2f * MpfChipW - MpfColTailW - 3f * MpRowGap;

    private IWindowControl? _mpfWindow;
    private WindowCenterer _mpfCenterer = null!;
    private MsSong? _mpfSong;              // the song whose files the window lists
    private string _mpfStatus = "";
    private long _mpfStatusKey = -1;
    private int _mpfOffset;
    private readonly MsCap _mpfSongCap = new();

    // Pool-slot caches: the file a slot showed last, its MpfRow, and its chip hover (reset when the slot shows another file).
    private readonly MpFile?[] _mpfSlotFile = new MpFile?[MpfPool];
    private readonly MpfRow?[] _mpfSlotRow = new MpfRow?[MpfPool];
    private readonly bool[] _mpfChipHover = new bool[MpfPool], _mpfFpsHover = new bool[MpfPool];

    private readonly List<MpFile> _mpfList = new();
    private MsSong? _mpfListSong;
    private int _mpfListGen = int.MinValue;

    private static readonly string[] MpfDegText = BuildDegText();
    private static string[] BuildDegText()
    {
        var a = new string[(int)MpfAngleMax + 1];
        for (int i = 0; i < a.Length; i++) a[i] = i.ToString(CultureInfo.InvariantCulture) + "°";
        return a;
    }

    private void InitMpFixesWindow()
    {
        _mpfWindow = RegisterWindow("photostudio.motionstudio.motionfixes", _loc.T("ms.fix.title"), 30, BuildMpfRoot(), MpfW, MpInWorld);
        _mpfCenterer = new WindowCenterer(_services.Framework, _mpfWindow, WindowCenterer.CentreOf(_mpWindow));
        InitMpfTip();   // help popover window (MotionStudio.FixesTip.cs)
    }

    // MORE "Motion fixes…": fresh folder listing, the main window's song, then show → front → centre (house open).
    private void OpenMotionFixes()
    {
        MpRefresh();
        _mpfSong = _msSong;
        MpfUiTick();
        _mpfCenterer.OpenCentred();
    }

    private void CloseMotionFixes()
    {
        try { _mpfCenterer?.Stop(); } catch { }
        _mpfWindow?.SetVisible(false);
        MpfCloseTipOf(0, 0);   // the help popover, if it shows ARM ANGLE …
        MpfCloseTipOf(MsMouthHelpId0, MsMouthHelpId0 + MsMouthPool - 1);   // … or a MOUTH row
    }

    // 10 Hz while shown (and on open): the song's file list + the header line, each rebuilt only when it changed.
    private void MpfUiTick()
    {
        if (_mpfSong != null && !_msSongs.Contains(_mpfSong))   // re-listed: the same folder again (a new MsSong object)
            _mpfSong = _msSongs.Find(s => s.Folder.Dir.Equals(_mpfSong.Folder.Dir, StringComparison.OrdinalIgnoreCase)) ?? _msSong;
        MpfListSync();
        MsMouthListSync();   // MOUTH rows (MotionStudio.MouthPanel.cs)
        int n = 0, m = 0;
        foreach (var f in _mpfList)
        {
            if (f.Fps == 60) m++;
            if (f.Kind == VmdKind.Dance && _mpfRows.TryGetValue(f.Path, out var r) && r.On) n++;
        }
        long key = ((long)n << 32) | (uint)m ^ ((long)(_msLangGen & 0xff) << 48) ^ ((long)(_mpfSong?.GetHashCode() ?? 0) << 16);
        if (key == _mpfStatusKey) return;
        _mpfStatusKey = key;
        string song = _mpfSong == null ? "" : _mpfSong.IsLoose ? L("ms.song.loose") : _mpfSong.Name;
        _mpfStatus = song.Length > 0 ? LF("ms.fix.status", song, Inv(n), Inv(m)) : LF("ms.fix.statusNoSong", Inv(n), Inv(m));
    }

    private void MpfListSync()
    {
        if (ReferenceEquals(_mpfListSong, _mpfSong) && _mpfListGen == _msListGen) return;
        _mpfListSong = _mpfSong; _mpfListGen = _msListGen;
        _mpfList.Clear();
        if (_mpfSong != null) foreach (var f in _mpfSong.Files) if (!f.IsMusic) _mpfList.Add(f);
    }

    // ── header art: the pre-drawn gear for the live canvas scale (same picker as the main window's) ──────────────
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

    // ── song combo (the main SONG rows, its own selection) ───────────────────────────────────────────────────────
    private string MpfSongCaption() => _mpfSong == null ? "" :
        MsCaption(_mpfSongCap, "ms.fix.song", _mpfSong.IsLoose ? L("ms.song.loose") : _mpfSong.Name);

    private int MpfSongSelected() { MsSongComboRows(); return _mpfSong == null ? -1 : _msSongRowSongs.IndexOf(_mpfSong); }

    private void MpfSongPick(int i) { if (i >= 0 && i < _msSongRowSongs.Count && _msSongRowSongs[i] is { } s) _mpfSong = s; }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildMpfRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(AccentIconBox(MpfIconPng, ToolIconSize, ToolGlyphSize), () => L("ms.fix.title"),
            new TextElement(() => _mpfStatus, Color: () => MutedColor(), NoWrap: true) { Ellipsize = true }),
        SectionPanel(() => L("ms.fix.files"), () => L("ms.fix.filesHint"),
            new ConditionalElement(() => MsHasSongs,   // in a column the combo stretches to the panel width
                MsPicker(MsSongComboRows, MpfSongCaption, MpfSongSelected, MpfSongPick, MpfInnerW, maxRows: 10),
                MsEmptyPicker("ms.song.none", MpfInnerW)),
            MpfColumnLabels(), MpfListBody()),
        MsMouthPanel(),   // MotionStudio.MouthPanel.cs
        SectionPanel(() => L("ms.fix.angle"), () => L("ms.fix.angleHint"),
            new RowElement(new HudElement[]
            {
                new CellElement(new TextElement(() => L("ms.fix.angle.label"), Color: () => MutedColor(), NoWrap: true)
                    { Ellipsize = true }, Width: MpfAngleLabelW),
                new CellElement(new SliderElement(() => _mpfAngleUi, MpfSetAngleUi, 0f, MpfAngleMax)
                    { SquareHandle = true, HandleSize = 14f }, Weight: 1f),
                new CellElement(new TextElement(() => MpfDegText[(int)Math.Clamp(_mpfAngleUi, 0f, MpfAngleMax)],
                    Color: () => TextColor(), Width: MpfAngleValueW, Align: TextAlign.Right, NoWrap: true), Width: MpfAngleValueW),
                MpfHelpButton(),   // MotionStudio.FixesTip.cs
            }, Gap: MpRowGap)),
    }, Gap: 8f);

    // File · Kind · T-pose · 60 FPS over the row columns (the tail = tile padding + scroll lane).
    private HudElement MpfColumnLabels() => new RowElement(new HudElement[]
    {
        new SpacerElement(MpfTilePadX - MpRowGap, 1f),
        new CellElement(MpfColLabel("ms.fix.colFile", TextAlign.Left, MpfFileColW), Weight: 1f),
        new CellElement(MpfColLabel("ms.fix.colKind", TextAlign.Left, MpfKindW), Width: MpfKindW),
        new CellElement(MpfColLabel("ms.fix.colTpose", TextAlign.Center, MpfChipW), Width: MpfChipW),
        new CellElement(MpfColLabel("ms.fix.colFps", TextAlign.Center, MpfChipW), Width: MpfChipW),
        new SpacerElement(MpfColTailW - MpRowGap, 1f),   // the row's own gap supplies the first MpRowGap
    }, Gap: MpRowGap);

    private HudElement MpfColLabel(string key, TextAlign align, float w) => new TextElement(() => L(key), Color: () => MutedColor(),
        Width: w, Align: align, NoWrap: true, FontSize: 11) { Bold = true, Ellipsize = true };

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
                new TextElement(() => L("ms.fix.empty"), Color: () => MutedColor(), Width: MpfInnerW - 20f, Align: TextAlign.Center,
                    NoWrap: true) { Ellipsize = true },
            }, Gap: 0.01f, Justify: RowJustify.Center));
    }

    // ── per-row state (pool slot i) ───────────────────────────────────────────────────────────────────────────────
    private MpFile? MpfFileAt(int i)
    {
        int k = _mpfOffset + i;
        return k >= 0 && k < _mpfList.Count ? _mpfList[k] : null;
    }

    // The slot's MpfRow; the dictionary is only consulted when the slot shows another file (scroll / re-list).
    private MpfRow? MpfRowAt(int i)
    {
        var f = MpfFileAt(i);
        if (f != _mpfSlotFile[i])
        {
            _mpfSlotFile[i] = f;
            _mpfSlotRow[i] = f == null ? null : MpfRowFor(f);
            _mpfChipHover[i] = _mpfFpsHover[i] = false;
        }
        return _mpfSlotRow[i];
    }

    private bool MpfIsDance(int i) => MpfFileAt(i) is { Scanned: true, Kind: VmdKind.Dance };
    private bool MpfKnown(int i) => MpfFileAt(i) is { Scanned: true } f && f.Info is { Kind: not VmdKind.Bad };
    private bool MpfRowOn(int i) => MpfRowAt(i)?.On == true;
    private void MpfToggleRow(int i) { if (MpfRowAt(i) is { } r && MpfIsDance(i)) MpfSetOn(r, !r.On); }
    private bool MpfRowFps60(int i) => MpfFileAt(i)?.Fps == 60;
    private void MpfToggleFps(int i) { if (MpfRowAt(i) is { } r) MpfSetFps60(r, !MpfRowFps60(i)); }   // MotionStudio.Fps.cs

    private bool MpfRowBad(int i) => MpfRowAt(i)?.State == MpfState.Failed || MpfFileAt(i)?.Last == MpBad;

    private ColorRgba MpfRowFill(int i) =>
        MpfRowAt(i) is { State: MpfState.Applied } r && MpNow - r.At < MpfFlashSec ? Over(StatusOn with { A = 0.22f }, TileColor()) : TileColor();

    // Kind options per CONTENT kind: Dance · Face / lip · Camera · "Auto: <content kind>" (= remove the override).
    private static readonly VmdKind[] MpfKinds = { VmdKind.Dance, VmdKind.FaceLip, VmdKind.Camera };
    private readonly Dictionary<VmdKind, List<string>> _mpfKindOpts = new();
    private int _mpfKindOptsGen = int.MinValue;

    private string MsKindName(VmdKind k) => L(k switch { VmdKind.FaceLip => "ms.kind.faceLip", VmdKind.Camera => "ms.kind.camera",
        _ => "ms.kind.dance" });

    private IReadOnlyList<string> MpfKindOptions(int i)
    {
        if (_mpfKindOptsGen != _msLangGen) { _mpfKindOptsGen = _msLangGen; _mpfKindOpts.Clear(); }
        var auto = MpfFileAt(i)?.Auto ?? VmdKind.Dance;
        if (!_mpfKindOpts.TryGetValue(auto, out var o))
        {
            o = new List<string>(4);
            foreach (var k in MpfKinds) o.Add(MsKindName(k));
            o.Add(LF("ms.kind.auto", MsKindName(auto)));
            _mpfKindOpts[auto] = o;
        }
        return o;
    }

    private int MpfKindIndex(int i) => MpfFileAt(i) is { } f ? Math.Max(0, Array.IndexOf(MpfKinds, f.Kind)) : 0;

    private void MpfKindPick(int i, int k)
    {
        if (MpfFileAt(i) is not { } f) return;
        MsSetKind(f, k >= 0 && k < MpfKinds.Length ? MpfKinds[k] : null);
    }

    // Pool element = Column[28 px tile, 2 px spacer] (house R15). Fixed cells: the weighted name takes what the kind /
    // chips leave. The Kind dropdown is composed on the TILE (MpTileDdFill — on a tile the default fill nearly vanished).
    private HudElement MpfRowEl(int i) => new ColumnElement(new HudElement[]
    {
        new BubbleElement(new RowElement(new HudElement[]
        {
            new CellElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MpfRowH),   // the row's height strut
                new TextElement(() => MpfFileAt(i)?.Name ?? "", Color: () => MpfRowBad(i) ? ErrorText : TextColor(), NoWrap: true)
                    { Bold = true, Ellipsize = true },
            }, Gap: 0.01f), Weight: 1f),
            new CellElement(new ConditionalElement(() => MpfKnown(i),
                new DropdownElement(() => MpfKindIndex(i), () => MpfKindOptions(i), k => MpfKindPick(i, k), Width: MpfKindW)
                {
                    Style = DropdownStyle.Pill, CornerRadius = RoundRadius(MpfRowH),
                    FillColorFn = MpTileDdFill, HoverFillColorFn = () => Over(TextColor() with { A = 0.08f }, MpTileDdFill()),
                },
                new TextElement(() => "—", Color: () => MutedColor(), Width: MpfKindW, Align: TextAlign.Center, NoWrap: true)),
                Width: MpfKindW),
            new CellElement(new ConditionalElement(() => MpfIsDance(i),
                MpfChip(i, () => MpfRowOn(i), () => MpfToggleRow(i), _mpfChipHover),
                new SpacerElement(MpfChipW, MpfChipH)), Width: MpfChipW),   // face / lip, camera: no T-pose
            MpfChip(i, () => MpfRowFps60(i), () => MpfToggleFps(i), _mpfFpsHover),
        }, Gap: MpRowGap))
        {
            FillColorFn = () => MpfRowFill(i), CornerRadius = 6f, PaddingX = MpfTilePadX, PaddingY = 0f,
        },
        new SpacerElement(0f, MpfRowGap),
    }, Gap: 0.01f);

    // ── On/Off chip (KB Stellar-Design-Language "Clickable on/off chip", 64×24 in both states) ─────────────────────
    // ONE fixed 64 px cell → a Conditional swapping two COMPLETE chips (on = bold green on a 22 % green wash, off = muted
    // on a 15 % muted wash), each Bubble{r11, MaxWidth 64} → Selectable{Bare} → Row[24 px strut, label], sharing the slot's
    // hover flag (+12 % wash). The wash is laid over the TILE so it reads on the row. Used for T-pose and 60 FPS alike.
    private HudElement MpfChip(int i, Func<bool> on, Action click, bool[] hover) => new CellElement(new ConditionalElement(on,
        MpfChipShell(i, new TextElement(() => L("ms.on"), Color: () => StatusOn, Width: MpfChipW, Align: TextAlign.Center,
                NoWrap: true, FontSize: 13) { Bold = true, CenterCaps = true, Ellipsize = true },
            () => Over(StatusOn with { A = MpfChipOnWash + (hover[i] ? MpfChipHoverWash : 0f) }, TileColor()), click, hover),
        MpfChipShell(i, new TextElement(() => L("ms.off"), Color: () => MutedColor(), Width: MpfChipW, Align: TextAlign.Center,
                NoWrap: true) { CenterCaps = true, Ellipsize = true },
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
