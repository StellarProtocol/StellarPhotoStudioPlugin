using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Camera tune" child window (experiment.cameratune) — approved addendum CAMERA TUNE (option A, child window) 2026-11-19.
// Opened from the CAMERA row-2 "Tune…" pill centred on the Motion Player and in front (WindowCenterer.OpenCentred, house
// rule). 360 px. Structure follows the Motion fixes / Clone player windows:
//   header      40 px accent tile + the Motion Player glyph, "Camera tune · <camera file>", muted status line
//   FINE-TUNE   "saved for this song": three rows [label 64 | square-knob slider 148 | value 56 | round "?"]
//               Height ±5 m · Distance ±10 m (+ = back) · Side ±5 m (help id 5) · Zoom 25–300 % (1 %), then a right-aligned
//               Neutral "Reset" pill (all → 0 / 0 / 0 / 100 %); saved per SONG (2026-12-01; window goes in phase 2b). Inner width 316 = 64 + 148 + 56 + 24 + 3×8.
// No camera file loaded → sliders recessed (fw ≥ 2.31 SliderElement.Enabled), Reset recessed; the "?" stay live.
// The "?" share the Motion fixes help popover (MotionStudio.FixesTip.cs, help ids 1..3).
// State / probe / engine hook: MotionStudio.CameraTune.cs.
//
// Performance: no tick, no per-frame work. Every Func reads a field or a pre-built string; the title is rebuilt only when
// the loaded camera file changes (reference compare).
internal sealed partial class MotionStudio
{
    private const float MpctW = 360f;
    private const float MpctInnerW = MpctW - 24f - 20f;   // 316: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    private const float MpctLabelW = 64f, MpctValueW = 56f, MpctResetW = 72f;
    private const float MpctSliderW = MpctInnerW - MpctLabelW - MpctValueW - MpfHelpSize - 3f * MpRowGap;   // 148
    private const string MpctHelpSub = "FINE-TUNE · HELP";
    private const string MpctHelpHeight = "Raises or lowers the whole camera path. + = higher, - = lower. " +
                                          "Use it when shots cut off heads or show too much floor.";
    private const string MpctHelpDist = "Moves the camera along the direction it looks. + = further back (more fits in), " +
                                        "- = closer.";
    private const string MpctHelpSide = "Slides the whole camera path sideways. + = to the right (seen from in front of " +
                                        "the dancers), - = to the left.";
    private const string MpctHelpZoom = "Changes how much the camera file zooms. Above 100 % = closer, below 100 % = wider. " +
                                        "Use it if every shot looks too tight or too loose.";

    private IWindowControl? _mpctWindow;
    private WindowCenterer _mpctCenterer = null!;
    private string _mpctTitle = "Camera tune";
    private string? _mpctTitleFor;

    private void InitMpCamTuneWindow()
    {
        _mpctWindow = RegisterWindow("photostudio.motionstudio.cameratune", "Camera tune", 31, BuildMpctRoot(), MpctW, MpInWorld);
        _mpctCenterer = new WindowCenterer(_services.Framework, _mpctWindow, WindowCenterer.CentreOf(_mpWindow));
    }

    // CAMERA "Tune…": show → front → centre on the Motion Player (house open).
    private void OpenCameraTune() => _mpctCenterer.OpenCentred();

    private void CloseCameraTune()
    {
        try { _mpctCenterer?.Stop(); } catch { }
        _mpctWindow?.SetVisible(false);
        MpfCloseTipOf(1, 3);   // its help popover, if one of ours is open
        MpfCloseTipOf(5, 5);   // Side
    }

    private bool MpctHasFile() => _mpCamTrack != null;

    private string MpctTitle()
    {
        if (!ReferenceEquals(_mpctTitleFor, _mpCamFile))
        {
            _mpctTitleFor = _mpCamFile;
            _mpctTitle = _mpCamFile.Length > 0 ? "Camera tune · " + _mpCamFile : "Camera tune";
        }
        return _mpctTitle;
    }

    private string MpctStatus() => MpctHasFile() ? "live while playing or frozen" : MpCamNoFiles;

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildMpctRoot() => new ColumnElement(new HudElement[]
    {
        // ToolHeader with a live title (the file name changes with the CAMERA pick).
        new RowElement(new HudElement[]
        {
            AccentIconBox(MpIconPng, ToolIconSize, ToolGlyphSize),
            new ColumnElement(new HudElement[]
            {
                new TextElement(MpctTitle, Color: () => TextColor(), Emphasis: true, NoWrap: true) { Ellipsize = true },
                new TextElement(MpctStatus, Color: () => MutedColor(), NoWrap: true) { Ellipsize = true },
            }, Gap: 2f),
        }, Gap: 10f),
        SectionPanel(() => "Fine-tune", () => "saved for this camera file",
            MpctRow("Height", MpCamTuneHGet, MpCamTuneHSet, (float)-MsCamHeightMax, (float)MsCamHeightMax, MpCamTuneHLabel,
                1, "Height", MpctHelpHeight),
            MpctRow("Distance", MpCamTuneDGet, MpCamTuneDSet, (float)-MsCamDistMax, (float)MsCamDistMax, MpCamTuneDLabel,
                2, "Distance", MpctHelpDist),
            MpctRow("Side", MpCamTuneSGet, MpCamTuneSSet, (float)-MsCamSideMax, (float)MsCamSideMax, MpCamTuneSLabel,
                5, "Side", MpctHelpSide),
            MpctRow("Zoom", MpCamTuneZGet, MpCamTuneZSet, (float)(MsCamZoomSliderMin * 100), (float)(MsCamZoomSliderMax * 100),
                MpCamTuneZLabel, 3, "Zoom", MpctHelpZoom),
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f),   // flexible: Reset sits at the right edge
                MpPillCell(PillOrRecessed(MpctHasFile, NeutralButton(() => "Reset", MsResetCameraTune, MpctResetW - MpPillInset),
                    () => "Reset", PanelColor, MpctResetW - MpPillInset), MpctResetW),
            }, Gap: MpRowGap)),
    }, Gap: 8f);

    // [label | slider | value | "?"] — fixed cells summing to MpctInnerW (the "?" is exactly 24 wide, R4).
    private HudElement MpctRow(string label, Func<float> get, Action<float> set, float min, float max, Func<string> value,
        int helpId, string helpTitle, string helpBody) => new RowElement(new HudElement[]
    {
        new CellElement(new TextElement(() => label, Color: () => MutedColor(), NoWrap: true), Width: MpctLabelW),
        new CellElement(new SliderElement(get, set, min, max, Enabled: MpctHasFile) { SquareHandle = true, HandleSize = 14f },
            Width: MpctSliderW),
        new CellElement(new TextElement(value, Color: () => MpctHasFile() ? TextColor() : MutedColor(), Width: MpctValueW,
            Align: TextAlign.Right, NoWrap: true), Width: MpctValueW),
        MpfHelpButton(helpId, helpTitle, MpctHelpSub, helpBody),   // MotionStudio.FixesTip.cs
    }, Gap: MpRowGap);
}
