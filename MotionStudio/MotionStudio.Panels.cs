using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — PART / PLAY panels (layout + the small handlers that only touch window state; the group itself is
// MotionStudio.Play.cs). Sliders are normalised 0..1 (SliderElement Min/Max are fixed at build time, the ranges
// here change with the dancers' motions / the part on stage) and snap to whole frames of the reference rate (30, or 60
// when You's / the first dancer's file is a "60 FPS" file — MotionStudio.Fps.cs). Value labels are cached strings
// rebuilt only when the shown frame (or rate) changes (no per-refresh formatting).
//
// PART runs over the SHARED timeline 0..longest dancer ("same for everyone"); a change applies at the next Play all.
// "Whole motion" on = 0..longest, and stays whole when the longest dancer changes (a new pick / a copy removed).
internal sealed partial class MotionStudio
{
    private const float MpLabelW = 52f, MpValueW = 52f, MpWholeW = 120f, MpLoopW = 64f, MpFaceW = 64f;

    private int  _mpStart, _mpEnd;          // part over the shared timeline, absolute frames at _mpRefFps (End ≥ Start + 1)
    private int  _mpPrevStart = -1, _mpPrevEnd = -1;   // last non-whole part, restored when "Whole motion" goes off
    private int  _mpPartLast;               // longest dancer's last frame at _mpRefFps (0 = nobody has a scanned motion)
    private bool _mpLoop;   // Loop chip: OFF by default and not persisted (Motion Studio, user 2026-12-01)

    private sealed class MpText { public int Key = int.MinValue, Fps; public string Text = ""; }
    private readonly MpText _mpStartText = new(), _mpEndText = new(), _mpFrameText = new(), _mpLongText = new();

    private static string MpTimeCached(MpText c, int frames, int fps)
    {
        if (c.Key != frames || c.Fps != fps) { c.Key = frames; c.Fps = fps; c.Text = MpTime(frames / (float)fps); }
        return c.Text;
    }

    private bool MpPartEditable => _mpPartLast > 0 && _mpState != MpState.Loading;
    private bool MpWhole => _mpPartLast > 0 && _mpStart == 0 && _mpEnd == _mpPartLast;

    // Longest dancer or reference rate changed (pick / copy removed / scan done / refresh / 60 FPS chip): whole stays
    // whole, else clamp. A new reference rate rescales the part so it keeps its place in seconds.
    private void MpPartRecalc()
    {
        int fps = MpRefFpsNow(), last = 0;
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i]?.Motion is { Last: > 0 } f) last = Math.Max(last, MpToRef(f.Last, f.Fps, fps));
        if (last == _mpPartLast && fps == _mpRefFps) return;
        bool whole = _mpPartLast <= 0 || MpWhole;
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

    private void MpToggleWhole()
    {
        int last = _mpPartLast;
        if (last <= 0 || _mpState == MpState.Loading) return;
        if (!MpWhole) { _mpPrevStart = _mpStart; _mpPrevEnd = _mpEnd; _mpStart = 0; _mpEnd = last; }
        else if (_mpPrevStart >= 0 && _mpPrevEnd <= last && _mpPrevEnd > _mpPrevStart)
        { _mpStart = _mpPrevStart; _mpEnd = _mpPrevEnd; }
    }

    private string MpLongestText()
    {
        if (_mpLongText.Key != _mpPartLast || _mpLongText.Fps != _mpRefFps)
        {
            _mpLongText.Key = _mpPartLast;
            _mpLongText.Fps = _mpRefFps;
            _mpLongText.Text = "longest dancer = " + MpTime(_mpPartLast / (float)_mpRefFps);
        }
        return _mpLongText.Text;
    }

    // One "Label  [slider]  value" row. The slider is house round-knob style; Enabled false = the recessed slider.
    private HudElement MpSliderRow(string label, Func<float> get, Action<float> set, Func<bool> enabled, Func<string> value) =>
        new RowElement(new HudElement[]
        {
            new CellElement(new TextElement(() => label, Color: () => MutedColor(), NoWrap: true), Width: MpLabelW),
            new CellElement(new SliderElement(get, set, 0f, 1f, enabled) { SquareHandle = true, HandleSize = 14f }, Weight: 1f),
            new CellElement(new TextElement(value, Color: () => TextColor(), Width: MpValueW, Align: TextAlign.Right,
                NoWrap: true), Width: MpValueW),
        }, Gap: 8f);

    // ── PART ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MpPartPanel() => SectionPanel(() => "Part", () => "same for everyone",
        MpSliderRow("Start", () => _mpPartLast > 0 ? _mpStart / (float)_mpPartLast : 0f, MpSetStart, () => MpPartEditable,
            () => MpTimeCached(_mpStartText, _mpPartLast > 0 ? _mpStart : 0, _mpRefFps)),
        MpSliderRow("End", () => _mpPartLast > 0 ? _mpEnd / (float)_mpPartLast : 0f, MpSetEnd, () => MpPartEditable,
            () => MpTimeCached(_mpEndText, _mpPartLast > 0 ? _mpEnd : 0, _mpRefFps)),
        new RowElement(new HudElement[]
        {
            TabChip("Whole motion", MpWholeW, () => MpWhole, MpToggleWhole),
            new SpacerElement(0f),   // flexible: pushes the muted line to the right edge
            new TextElement(MpLongestText, Color: () => MutedColor(), NoWrap: true),
        }, Gap: 6f));

    // ── PLAY ──────────────────────────────────────────────────────────────────────────────────────────────────────
    // Row 1: Play all · Stop (recessed when idle; the slot becomes Cancel while loading, same width) · Loop chip on the
    // right. Row 1b (addendum START): Count-in dropdown · Hide window chip · hotkey hint (.Start.cs). Row 2: Body · Face chips (the other one is locked ON, non-clickable, while one is off — MotionStudio.Body.cs) + muted
    // "what moves" on the right, held at 28 px like the pill rows. Row 3: Frame slider over the part on stage.
    // Row 4 (addendum EXACT FRAME, 2026-11-19): ‹ · exact-frame box · › · "f · 30 fps" … one 120 px Freeze here / Resume
    // toggle pill — MotionStudio.FrameRow.cs (it replaced the old Freeze here · Resume pair: same height).
    // Fixed cells that add up to the panel width (MpInnerW, MotionStudio.StagePanel.cs): the first build used
    // cells narrower than the pills (label + 12 instead of + 24), so Play all overflowed onto Stop — "fused" pills.
    private const float MpPlayCell  = (MpInnerW - MpLoopW - 2f * MpRowGap) / 2f;   // 176

    private HudElement MpPlayPanel()
    {
        const float pw = MpPlayCell - MpPillInset;
        return SectionPanel(() => "Play", () => "everyone in sync",
            new RowElement(new HudElement[]
            {
                // Recessed during a count-in too; the Stop slot reads Cancel while counting or loading (same width).
                MpPillCell(PillOrRecessed(() => MpCanPlay && !MpCounting, PrimaryButton(() => "Play all", MpPlayAllStart, pw),
                    () => "Play all", PanelColor, pw), MpPlayCell),
                MpPillCell(new ConditionalElement(() => _mpState == MpState.Loading || MpCounting,
                    NeutralButton(() => "Cancel", MpCancelAny, pw),
                    PillOrRecessed(() => MpGroupActive,
                        NeutralButton(() => "Stop", MpStopFromUser, pw), () => "Stop", PanelColor, pw)), MpPlayCell),
                TabChip("Loop", MpLoopW, () => _mpLoop, MpToggleLoop),
            }, Gap: MpRowGap),
            MpStartRow(),   // addendum START (2026-11-20): Count-in · Hide window · hotkey hint — MotionStudio.Start.cs
            new RowElement(new HudElement[]
            {
                MpChipIf(() => _mpFaceOn, "Body", MpBodyW, () => _mpBodyOn, MpToggleBody),
                MpChipIf(() => _mpBodyOn, "Face", MpFaceW, () => _mpFaceOn, MpToggleFace),
                new SpacerElement(0f),   // flexible: pushes the muted line to the right edge
                // The 28 px strut rides with the text (as the row's own first child it would add a gap before Body).
                new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, PillHeight),
                    new TextElement(() => "what moves", Color: () => MutedColor(), NoWrap: true),
                }, Gap: 0.01f),
            }, Gap: MpRowGap),
            MpSliderRow("Frame", MpFrameGet, MpFrameSet, () => MpGroupActive,
                () => MpTimeCached(_mpFrameText, (int)MathF.Round(MpFrameGet() * MpPartLen * _mpGroupFps), _mpGroupFps)),
            MpFrameRow());   // MotionStudio.FrameRow.cs
    }
}
