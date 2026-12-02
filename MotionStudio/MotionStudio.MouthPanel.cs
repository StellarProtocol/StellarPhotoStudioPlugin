using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion fixes — MOUTH panel (approved 2026-12-02), between MOTION FILES and ARM ANGLE:
//   caption "MOUTH" · hint "face / lip files of this song", column labels File · Open wider · Timing, then one 28 px tile
//   row (+2 gap) per file of the selected song that carries face keys: every Face / lip file, plus Dance files with morph
//   keys (their built-in face). A VirtualList 3 rows high scrolls past that. Row = bold name (fills, ellipsized) ·
//   ‹ [200 %] › · ‹ [+4 f] › · round "?" (both settings explained). Bottom right: neutral "Reset mouth" (this song's rows
//   back to 100 % / 0 f; recessed when nothing to reset).
//   Open wider  100–300 %, step 10 (‹ ›; a typed value rounds to 10): Vmd/MouthCurve.cs on the sung vowels only.
//   Timing      −15…+15 frames at 30 fps, step 1; + = the mouth moves LATER (face tracks sampled at t − frames/30, on top of
//               the existing lead).
// Both belong to the FILE (MpFile.MouthPct / MouthShift), written into the song's song.json at once (debounced, as T-pose /
// 60 FPS — MsFileFixChanged) and applied LIVE by the face tick (MotionStudio.Face.cs: MsMouthSource picks the dancer's
// mouth file = its last layer with face keys, else its dance file). No re-conversion.
// ⚠️ Toolkit: rows are 28 px, not the prototype's 26 — the typed box (InputElement) is a fixed 28 px in SDK 2.37.
// Performance: the list is rebuilt by the Motion fixes 10 Hz tick while shown (into the same List, no allocation once
// sized); box strings come from static tables; nothing per frame.
internal sealed partial class MotionStudio
{
    private const int   MsMouthRows = 3, MsMouthPool = MsMouthRows + 2;
    private const float MsMouthListH = MsMouthRows * MpfRowPitch - MpfRowGap;   // 88: ends flush with a tile
    private const float MsMouthBoxW = 56f;
    private const float MsMouthGroupW = 2f * MsStepBtnW + MsMouthBoxW + 2f * MsStepGap;   // 116: ‹ box ›
    private const int   MsMouthShiftMax = 15;
    private const int   MsMouthHelpId0 = MsHelpTposeId0 + MsDancerPool;   // help ids 18 .. 22 (.FixesTip.cs)
    private const float MsMouthResetW = 152f;   // label box 128 ≥ "Atur ulang mulut" / "I-reset ang bibig" ≈ 120 (R10)

    private static readonly string[] MsMouthPctText = BuildMouthPct(), MsMouthShiftText = BuildMouthShift();

    private static string[] BuildMouthPct()
    {
        var a = new string[(MouthCurve.MaxPercent - MouthCurve.MinPercent) / MouthCurve.StepPercent + 1];
        for (int i = 0; i < a.Length; i++) a[i] = (MouthCurve.MinPercent + i * MouthCurve.StepPercent).ToString(CultureInfo.InvariantCulture) + " %";
        return a;
    }

    private static string[] BuildMouthShift()
    {
        var a = new string[2 * MsMouthShiftMax + 1];
        for (int i = 0; i < a.Length; i++)
        {
            int v = i - MsMouthShiftMax;
            a[i] = (v > 0 ? "+" : "") + v.ToString(CultureInfo.InvariantCulture) + " f";
        }
        return a;
    }

    private static int MsMouthPctClamp(int pct)
    {
        int k = (int)MathF.Round(Math.Clamp(pct, MouthCurve.MinPercent, MouthCurve.MaxPercent) / (float)MouthCurve.StepPercent);
        return k * MouthCurve.StepPercent;
    }

    private readonly List<MpFile> _msMouthList = new();
    private int _msMouthOffset;
    private readonly MpFile?[] _msMouthSlotFile = new MpFile?[MsMouthPool];
    private readonly MsStep[] _msMouthPctStep = MsSteps(MsMouthPool), _msMouthShiftStep = MsSteps(MsMouthPool);

    private static MsStep[] MsSteps(int n) { var a = new MsStep[n]; for (int i = 0; i < n; i++) a[i] = new MsStep(); return a; }

    // ── data ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private static bool MsHasMouth(MpFile f) =>
        !f.IsMusic && (f.Kind == VmdKind.FaceLip || (f.Kind == VmdKind.Dance && f.Info is { MorphKeys: > 0 }));

    // Face tick (per dancer, per frame): the file whose mouth keys this dancer shows. No allocation.
    private static MpFile? MsMouthSource(MpDancer d)
    {
        for (int k = d.Layers.Count - 1; k >= 0; k--)
            if (d.Layers[k].Info is { MorphKeys: > 0 }) return d.Layers[k];
        return d.Motion;
    }

    // Motion fixes 10 Hz tick while shown: the song's mouth files, in file order (kinds / scans may change any time).
    private void MsMouthListSync()
    {
        _msMouthList.Clear();
        if (_mpfSong != null) foreach (var f in _mpfSong.Files) if (MsHasMouth(f)) _msMouthList.Add(f);
    }

    private MpFile? MsMouthAt(int i)
    {
        int k = _msMouthOffset + i;
        var f = k >= 0 && k < _msMouthList.Count ? _msMouthList[k] : null;
        if (f != _msMouthSlotFile[i])   // the slot shows another file: its typing / hover state starts over
        {
            _msMouthSlotFile[i] = f;
            _msMouthPctStep[i] = new MsStep();
            _msMouthShiftStep[i] = new MsStep();
        }
        return f;
    }

    private void MsSetMouthPct(MpFile f, int pct)
    {
        pct = MsMouthPctClamp(pct);
        if (pct == f.MouthPct) return;
        f.MouthPct = pct;
        MsFileFixChanged(f.Path);   // song.json, debounced (MotionStudio.SongStore.cs)
    }

    private void MsSetMouthShift(MpFile f, int frames)
    {
        frames = Math.Clamp(frames, -MsMouthShiftMax, MsMouthShiftMax);
        if (frames == f.MouthShift) return;
        f.MouthShift = frames;
        MsFileFixChanged(f.Path);
    }

    private bool MsMouthAnySet()
    {
        foreach (var f in _msMouthList) if (f.MouthPct != MouthCurve.MinPercent || f.MouthShift != 0) return true;
        return false;
    }

    private void MsMouthReset()
    {
        foreach (var f in _msMouthList) { MsSetMouthPct(f, MouthCurve.MinPercent); MsSetMouthShift(f, 0); }
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MsMouthPanel() => SectionPanel(() => L("ms.mouth.cap"), () => L("ms.mouth.hint"),
        new RowElement(new HudElement[]
        {
            new SpacerElement(MpfTilePadX - MpRowGap, 1f),
            new CellElement(MpfColLabel("ms.fix.colFile", TextAlign.Left, MsMouthFileColW), Weight: 1f),
            new CellElement(MpfColLabel("ms.mouth.colOpen", TextAlign.Center, MsMouthGroupW), Width: MsMouthGroupW),
            new CellElement(MpfColLabel("ms.mouth.colTiming", TextAlign.Center, MsMouthGroupW), Width: MsMouthGroupW),
            new SpacerElement(MpfHelpSize + MpfColTailW - MpRowGap, 1f),   // over the "?" + the tile tail
        }, Gap: MpRowGap),
        MsMouthListBody(),
        new RowElement(new HudElement[]
        {
            new SpacerElement(0f),   // flexible: the pill sits at the right edge
            MpPillCell(PillOrRecessed(MsMouthAnySet, NeutralButton(() => L("ms.mouth.reset"), MsMouthReset, MsMouthResetW - MpPillInset),
                () => L("ms.mouth.reset"), PanelColor, MsMouthResetW - MpPillInset), MsMouthResetW),
        }, Gap: MpRowGap));

    // The File label's real column (row minus the two groups, the "?", the tails and 4 gaps).
    private const float MsMouthFileColW = MpfInnerW - MpfTilePadX - 2f * MsMouthGroupW - MpfHelpSize - MpfColTailW - 2f * MpRowGap;

    private HudElement MsMouthListBody()
    {
        var pool = new HudElement[MsMouthPool];
        for (int i = 0; i < pool.Length; i++) pool[i] = MsMouthRow(i);
        return new ConditionalElement(() => _msMouthList.Count > 0,
            new VirtualListElement(Count: () => _msMouthList.Count, RowHeight: MpfRowPitch, Pool: pool,
                OnWindow: first => _msMouthOffset = first, Height: MsMouthListH),
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MsMouthListH),
                new TextElement(() => L("ms.mouth.empty"), Color: () => MutedColor(), Width: MpfInnerW - 20f, Align: TextAlign.Center,
                    NoWrap: true) { Ellipsize = true },
            }, Gap: 0.01f, Justify: RowJustify.Center));
    }

    // Pool element = Column[28 px tile, 2 px spacer] (house R15), as the MOTION FILES rows.
    private HudElement MsMouthRow(int i) => new ColumnElement(new HudElement[]
    {
        new BubbleElement(new RowElement(new HudElement[]
        {
            new CellElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MpfRowH),   // the row's height strut
                new TextElement(() => MsMouthAt(i)?.Name ?? "", Color: () => TextColor(), Width: 1f, NoWrap: true)
                    { Bold = true, Ellipsize = true },
            }, Gap: 0.01f), Weight: 1f),
            MsMouthBox(i, _msMouthPctStep, () => MsMouthAt(i) is { } f ? MsMouthPctText[(f.MouthPct - MouthCurve.MinPercent) / MouthCurve.StepPercent] : "",
                (f, v) => MsSetMouthPct(f, (int)MathF.Round(v)), (f, dir) => MsSetMouthPct(f, f.MouthPct + dir * MouthCurve.StepPercent)),
            MsMouthBox(i, _msMouthShiftStep, () => MsMouthAt(i) is { } f ? MsMouthShiftText[f.MouthShift + MsMouthShiftMax] : "",
                (f, v) => MsSetMouthShift(f, (int)MathF.Round(v)), (f, dir) => MsSetMouthShift(f, f.MouthShift + dir)),
            MpfHelpButton(MsMouthHelpId0 + i, "ms.mouth.help.title", "ms.mouth.help.sub", "ms.mouth.help.body"),
        }, Gap: MpRowGap))
        {
            FillColorFn = () => TileColor(), CornerRadius = 6f, PaddingX = MpfTilePadX, PaddingY = 0f,
        },
        new SpacerElement(0f, MpfRowGap),
    }, Gap: 0.01f);

    // ‹ [box] › — the StepRow pieces (24 px round steps, a typed box: Enter / click away applies; echo rules as MsStepRow).
    private HudElement MsMouthBox(int i, MsStep[] steps, Func<string> text, Action<MpFile, float> typed, Action<MpFile, int> nudge)
    {
        Func<bool> on = () => MsMouthAt(i) != null;
        string Get()
        {
            var st = steps[i];
            if (st.Editing) return st.Edit;
            return st.Shown = text();
        }
        void Change(string? s)
        {
            var st = steps[i];
            s ??= "";
            if (!st.Editing && s == st.Shown) return;   // the echo of our own seed
            st.Editing = true; st.Edit = s;
        }
        void Submit(string? s)
        {
            var st = steps[i];
            if (!st.Editing) return;
            st.Editing = false;
            if (MsMouthAt(i) is { } f && Plugin.ParseNumber(s ?? st.Edit) is { } v) typed(f, v);
        }
        return new RowElement(new HudElement[]
        {
            MsStepBtn("‹", () => steps[i].LessHover, h => steps[i].LessHover = h, () => { if (MsMouthAt(i) is { } f) nudge(f, -1); }, on),
            new CellElement(new InputElement(Get, Submit, MsMouthBoxW, Change) { SingleLine = true, Locked = () => !on() }, Width: MsMouthBoxW),
            MsStepBtn("›", () => steps[i].MoreHover, h => steps[i].MoreHover = h, () => { if (MsMouthAt(i) is { } f) nudge(f, +1); }, on),
        }, Gap: MsStepGap);
    }
}
