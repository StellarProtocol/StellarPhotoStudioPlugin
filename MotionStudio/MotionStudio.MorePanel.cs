using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — MORE panel (prototype §1, right column bottom; "only if something looks off") + the PART state.
//   row 1  "Part" · Whole song chip · muted "or pick start / end" (whole) / "<length> selected" (a picked part)
//   row 2  RESERVED — Whole song off: [Start slider value] [End slider value] over the shared timeline; Whole song on: an
//          empty 28 px strut, so switching never changes the window height (the prototype's dropped "Maestro Link" row
//          gave the space; Maestro Link is not part of Motion Studio)
//   row 3  "What moves" · Body · Face chips (one locked ON while the other is off — MotionStudio.Body.cs)
//   row 4  right-aligned "Motion fixes…" (opens the Motion fixes window, MotionStudio.FixesWindow.cs)
//
// PART runs over the SHARED timeline 0..longest dancer ("same for everyone"); a change applies at the next Play all.
// Sliders are normalised 0..1 (SliderElement Min/Max are fixed at build) and snap to whole frames of the reference rate
// (30, or 60 when You's / the first dancer's file is a "60 FPS" file — MotionStudio.Fps.cs). Value labels are cached
// strings rebuilt only when the shown frame (or rate) changes. Whole song on = 0..longest, and stays whole when the
// longest dancer changes (a new pick / a copy removed).
internal sealed partial class MotionStudio
{
    private const float MsMoreLabelW = 86f, MpWholeW = 104f, MpFaceW = 64f, MsFixesW = 132f;
    private const float MsPartLabelW = 40f, MsPartValueW = 44f;
    private const float MsPartSliderW = (MsRightInner - 2f * (MsPartLabelW + MsPartValueW) - 5f * MsStepGap) / 2f;   // ~91

    private int  _mpStart, _mpEnd;          // part over the shared timeline, absolute frames at _mpRefFps (End ≥ Start + 1)
    private int  _mpPrevStart = -1, _mpPrevEnd = -1;   // last picked part, restored when Whole song goes off again
    private int  _mpPartLast;               // longest dancer's last frame at _mpRefFps (0 = nobody has a scanned motion)
    private bool _msPartPick;               // Whole song chip OFF = the Start / End sliders show
    private bool _mpLoop;   // Loop chip: OFF by default and not persisted (Motion Studio, user 2026-12-01)

    private sealed class MpText { public int Key = int.MinValue, Fps; public string Text = ""; }
    private readonly MpText _mpStartText = new(), _mpEndText = new(), _msSelText = new();
    private int _msSelGen = int.MinValue;
    private string _msSelLine = "";

    private static string MpTimeCached(MpText c, int frames, int fps)
    {
        if (c.Key != frames || c.Fps != fps) { c.Key = frames; c.Fps = fps; c.Text = MpTime(frames / (float)fps); }
        return c.Text;
    }

    private bool MpPartEditable => _mpPartLast > 0 && _mpState != MpState.Loading;
    private bool MpWhole => !_msPartPick;

    // Longest dancer or reference rate changed (pick / copy removed / scan done / refresh / 60 FPS chip): whole stays
    // whole, else clamp. A new reference rate rescales the part so it keeps its place in seconds.
    private void MpPartRecalc()
    {
        int fps = MpRefFpsNow(), last = 0;
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i]?.Motion is { Last: > 0 } f) last = Math.Max(last, MpToRef(f.Last, f.Fps, fps));
        if (last == _mpPartLast && fps == _mpRefFps) return;
        bool whole = _mpPartLast <= 0 || !_msPartPick;
        if (fps != _mpRefFps)
        {
            _mpStart = MpFromRef(_mpStart, fps, _mpRefFps);   // old reference frames → new ones
            _mpEnd = MpFromRef(_mpEnd, fps, _mpRefFps);
            _mpRefFps = fps;
        }
        _mpPartLast = last;
        _mpPrevStart = _mpPrevEnd = -1;
        if (last <= 0) { _mpStart = _mpEnd = 0; return; }
        if (whole) { _mpStart = 0; _mpEnd = last; return; }
        _mpEnd = Math.Clamp(_mpEnd, 1, last);
        _mpStart = Math.Clamp(_mpStart, 0, _mpEnd - 1);
    }

    private void MpSetStart(float v)
    {
        int last = _mpPartLast;
        if (last <= 0) return;
        _mpStart = Math.Clamp((int)MathF.Round(v * last), 0, _mpEnd - 1);
    }

    private void MpSetEnd(float v)
    {
        int last = _mpPartLast;
        if (last <= 0) return;
        _mpEnd = Math.Clamp((int)MathF.Round(v * last), _mpStart + 1, last);
    }

    // Whole song on → the part becomes 0..longest (the picked one is kept for the way back); off → the last picked part
    // (or still the whole timeline, now editable).
    private void MpToggleWhole()
    {
        int last = _mpPartLast;
        if (_mpState == MpState.Loading) return;
        _msPartPick = !_msPartPick;
        if (last <= 0) return;
        if (!_msPartPick) { _mpPrevStart = _mpStart; _mpPrevEnd = _mpEnd; _mpStart = 0; _mpEnd = last; }
        else if (_mpPrevStart >= 0 && _mpPrevEnd <= last && _mpPrevEnd > _mpPrevStart) { _mpStart = _mpPrevStart; _mpEnd = _mpPrevEnd; }
    }

    // Row 1 right: "or pick start / end" (whole) / "1:12.4 selected" (picked) — cached per length + language.
    private string MsPartLine()
    {
        if (!_msPartPick) return L("ms.part.pickHint");
        string len = MpTimeCached(_msSelText, Math.Max(0, _mpEnd - _mpStart), _mpRefFps);
        if (_msSelGen != _msLangGen || !ReferenceEquals(_msSelFor, len))
        {
            _msSelGen = _msLangGen; _msSelFor = len;
            _msSelLine = LF("ms.part.selected", len);
        }
        return _msSelLine;
    }

    private string? _msSelFor;

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Label cell that also carries the row's 28 px height strut (a strut as the row's own first child would add a gap).
    private HudElement MsMoreLabel(string key) => new CellElement(new RowElement(new HudElement[]
    {
        new SpacerElement(0f, PillHeight),
        new TextElement(() => L(key), Color: () => MutedColor(), NoWrap: true) { Ellipsize = true },
    }, Gap: 0.01f), Width: MsMoreLabelW);

    // The value label keeps a steady baseline while its slider drags (MsInkPad, MotionStudio.LiveUi.cs).
    private HudElement MsPartSlider(string key, Func<float> get, Action<float> set, Func<string> value)
    {
        var steady = new MsSteadyText();
        return MsPartSliderRow(key, get, set, () => MsSteady(steady, value(), right: true));
    }

    private HudElement MsPartSliderRow(string key, Func<float> get, Action<float> set, Func<string> value) =>
        new RowElement(new HudElement[]
    {
        new CellElement(new TextElement(() => L(key), Color: () => MutedColor(), NoWrap: true) { Ellipsize = true }, Width: MsPartLabelW),
        new CellElement(new SliderElement(get, set, 0f, 1f, () => MpPartEditable) { SquareHandle = true, HandleSize = 14f,
            Width = MsPartSliderW }, Width: MsPartSliderW),
        new CellElement(new TextElement(value, Color: () => TextColor(), Width: MsPartValueW, Align: TextAlign.Right, NoWrap: true),
            Width: MsPartValueW),
    }, Gap: MsStepGap);

    private HudElement MsMorePanel() => SectionPanel(() => L("ms.more.cap"), () => L("ms.more.hint"),
        new RowElement(new HudElement[]
        {
            MsMoreLabel("ms.more.part"),
            TabChip("ms.more.whole", MpWholeW, () => MpWhole, MpToggleWhole),
            MsFill(new TextElement(MsPartLine, Color: () => MutedColor(), Align: TextAlign.Right)),   // right edge, fills the rest
        }, Gap: MpRowGap),
        new RowElement(new HudElement[]
        {
            new SpacerElement(0f, PillHeight),
            new ConditionalElement(() => _msPartPick, new RowElement(new HudElement[]
            {
                MsPartSlider("ms.more.start", () => _mpPartLast > 0 ? _mpStart / (float)_mpPartLast : 0f, MpSetStart,
                    () => MpTimeCached(_mpStartText, _mpPartLast > 0 ? _mpStart : 0, _mpRefFps)),
                MsPartSlider("ms.more.end", () => _mpPartLast > 0 ? _mpEnd / (float)_mpPartLast : 0f, MpSetEnd,
                    () => MpTimeCached(_mpEndText, _mpPartLast > 0 ? _mpEnd : 0, _mpRefFps)),
            }, Gap: MsStepGap)),
        }, Gap: 0.01f),
        new RowElement(new HudElement[]
        {
            MsMoreLabel("ms.more.moves"),
            MpChipIf(() => _mpFaceOn, "ms.more.body", MpBodyW, () => _mpBodyOn, MpToggleBody),
            MpChipIf(() => _mpBodyOn, "ms.more.face", MpFaceW, () => _mpFaceOn, MpToggleFace),
        }, Gap: MpRowGap),
        new RowElement(new HudElement[]
        {
            new SpacerElement(0f),   // flexible: the pill sits at the right edge
            MpPillCell(NeutralButton(() => L("ms.more.fixes"), OpenMotionFixes, MsFixesW - MpPillInset), MsFixesW),
        }, Gap: MpRowGap));
}
