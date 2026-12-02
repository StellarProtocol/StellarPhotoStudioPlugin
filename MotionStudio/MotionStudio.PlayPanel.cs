using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — PLAY panel (prototype §1 / §5a-b), right column top. Caption hint "everyone in sync" + the CURRENT play
// hotkey binding (nothing while unbound — all hotkeys ship unbound).
//   row 1  big 36 px Play toggle (Primary, fills): "▶ Play all" / "⏸ Pause" / "▶ Resume" / "▶ Play from here"
//          (MotionStudio.Pause.cs) · Stop (96, recessed while idle; reads Cancel during a count-in / load)
//   row 2  timeline: current time · slider over the part (playing: drop = seek, .Seek.cs; paused: re-poses everyone;
//          stopped: drop = pose everyone there, paused) · part length
//   row 3  ‹ exact-frame box › "frame" … the state's hint (MotionStudio.FrameRow.cs)
//   row 4  chips Loop (default OFF, not saved) · Hide window · Count-in pill dropdown (MotionStudio.Start.cs)
//   row 5  "Dancing runs at N / s and may look choppy" · How to fix · ? while the 60 Hz rate isn't granted; empty otherwise,
//          its height always reserved (MotionStudio.RateWarn.cs)
//   row 6  DEVELOPER MODE ONLY: Maestro Link — room code · Join / Leave · Start offset ‹ box › (MotionStudio.LinkUi.cs);
//          absent with Developer Mode off (the window is today's height), +34 px on BOTH columns while on
// The ▶ / ⏸ are Photo Studio's own pre-drawn glyphs (Resources/icons/<px>/play.png, pause.png — the Pose panel's pair,
// hinted per size by tools/icons/gen-studio-icons.py), tinted with the pill label colour — "▶" as text is not trusted
// in a bold pill label and the font has no "⏸" (KB §6 glyph list).
// Fixed cells summing to the panel's inner width (376), so a label change never moves a neighbour.
internal sealed partial class MotionStudio
{
    private const float MsBigH = 36f, MsBigStrut = MsBigH - 2f * SelectablePadY;   // 28 + 4 + 4
    private const float MsStopW = 96f, MsPlayW = MsRightInner - MsStopW - MpRowGap;  // 272
    private const float MsTimeW = 48f, MpLoopW = 64f, MpHideWinW = 112f, MpCountDropW = 150f, MsPlayGlyph = 15f;
    private static readonly int[] MsPlaySizes = { 12, 15, 16, 24 };

    private readonly MpText _msNowText = new(), _msLenText = new();

    // ── play glyph ────────────────────────────────────────────────────────────────────────────────────────────────
    // ▶ normally, ⏸ while playing. Both cached per scale so the polled Func hands back the SAME array (ImageElement.Live).
    private float _msPlayScale = -1f;
    private byte[]? _msPlayPicked, _msPausePicked;

    private byte[]? MsPlayPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale != _msPlayScale || _msPlayPicked == null)
        {
            _msPlayScale = scale;
            float want = MsPlayGlyph * scale;
            int pick = MsPlaySizes[^1];
            foreach (int s in MsPlaySizes) if (s >= want - 0.05f) { pick = s; break; }
            _msPlayPicked = CachedRes("Stellar.PhotoStudio.icons." + Inv(pick) + ".play.png") ?? _msPlayPicked;
            _msPausePicked = CachedRes("Stellar.PhotoStudio.icons." + Inv(pick) + ".pause.png") ?? _msPausePicked;
        }
        return _mpState == MpState.Playing ? _msPausePicked : _msPlayPicked;
    }

    // ── big pills (36 px, r17, bold 15) ───────────────────────────────────────────────────────────────────────────
    private HudElement MsBigLabel(Func<string> label, Func<ColorRgba> text, float labelW, bool glyph) =>
        new RowElement(new HudElement[]
        {
            new SpacerElement(PillPadX, MsBigStrut),
            new CellElement(new RowElement(glyph
                ? new HudElement[]
                {
                    new ImageElement(MsPlayPng, (int)MsPlayGlyph, (int)MsPlayGlyph) { Live = true, Tint = () => text() },
                    new TextElement(label, Color: () => text(), NoWrap: true, FontSize: 15) { Bold = true, CenterCaps = true, Ellipsize = true },
                }
                : new HudElement[]
                {
                    new TextElement(label, Color: () => text(), NoWrap: true, FontSize: 15) { Bold = true, CenterCaps = true, Ellipsize = true },
                }, Gap: 8f, Justify: RowJustify.Center), Width: labelW),
            new SpacerElement(PillPadX, MsBigStrut),
        }, Gap: 0.01f, Justify: RowJustify.Center);

    private HudElement MsBigPill(Func<string> label, Func<ColorRgba> fill, Func<ColorRgba> text, Action click, float labelW,
        bool glyph = false) => new BubbleElement(new SelectableElement(MsBigLabel(label, text, labelW, glyph), OnClick: click))
        {
            FillColorFn = () => fill(), PaddingX = 0f, PaddingY = 0f, CornerRadius = RoundRadius(MsBigH),
        };

    private HudElement MsBigRecessed(Func<string> label, float labelW, bool glyph = false) => new BubbleElement(
        MsBigLabel(label, () => RecessedLabel(PanelColor()), labelW, glyph))
        {
            FillColorFn = () => RecessShade, PaddingX = SelectablePadX, PaddingY = SelectablePadY, CornerRadius = RoundRadius(MsBigH),
        };

    // ── texts ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // Playing: the live step (MotionStudio.LiveUi.cs), so it changes MsLiveHz times a second in step with the header.
    private string MsNowText() => MpTimeCached(_msNowText,
        MpGroupActive ? (int)MathF.Round(MsLiveT() * _mpGroupFps) : _mpFrameTouched ? (int)MathF.Round(_mpFrameT * _mpRefFps) : 0,
        MpGroupActive ? _mpGroupFps : _mpRefFps);

    private string MsLenText() => MpGroupActive
        ? MpTimeCached(_msLenText, _mpGroupEnd - _mpGroupStart, _mpGroupFps)
        : MpTimeCached(_msLenText, Math.Max(0, _mpEnd - _mpStart), _mpRefFps);

    // The labels as drawn: steady baseline (MsInkPad, .LiveUi.cs) — the time label no longer hops as it counts.
    private readonly MsSteadyText _msNowSteady = new(), _msLenSteady = new();

    private string MsNowLabel()
    {
        string s = MsNowText();
        if (!ReferenceEquals(s, _msNowSteady.Of)) MsUiCount(ref _msUiTime);
        MsUiCount(ref _msUiPolls);
        return MsSteady(_msNowSteady, s, right: false);
    }

    private string MsLenLabel() => MsSteady(_msLenSteady, MsLenText(), right: true);

    // "everyone in sync · F7" — the binding part only while the play action is bound; rebuilt when it / the language changes.
    private KeyBinding? _msHintPlay;
    private int _msHintGen = int.MinValue;
    private string _msHint = "";

    private string MsPlayHint()
    {
        KeyBinding? p = _mpKeyPlay?.CurrentBinding;
        if (_msHintGen == _msLangGen && EqualityComparer<KeyBinding?>.Default.Equals(p, _msHintPlay)) return _msHint;
        _msHintGen = _msLangGen; _msHintPlay = p;
        _msHint = p is { } k ? L("ms.play.hint") + " · " + k : L("ms.play.hint");
        return _msHint;
    }

    // ── live cells (.LiveBox.cs) ──────────────────────────────────────────────────────────────────────────────────
    // Time label: 48 × 28 live box (fw 2.38+) — its changes re-lay-out only the box. Older framework: its own transparent,
    // fixed-width bubble — a text change inside a BubbleElement re-measures the INNERMOST bubble only; this one's width
    // never changes, so the PLAY panel's bubble isn't re-measured at every step of the clock (.LiveUi.cs). Either way the
    // row's 28 px height strut rides in the time cell.
    private HudElement MsTimeCell()
    {
        var row = new RowElement(new HudElement[]
        {
            new SpacerElement(0f, PillHeight),
            new TextElement(MsNowLabel, Color: () => MutedColor(), Width: MsTimeW, NoWrap: true),
        }, Gap: 0.01f);
        if (MsTryBox("ms.time", row, MsTimeW, PillHeight, out var box)) return box;
        return new BubbleElement(row) { FillColor = Transparent, PaddingX = 0f, PaddingY = 0f, MaxWidth = MsTimeW };
    }

    // Timeline: fills the row's leftover width, 28 high (the row's height), knob centred as before.
    private HudElement MsSeekSlider()
    {
        var slider = new SliderElement(MpFrameGet, MpFrameSet, 0f, 1f, () => MpGroupActive || MsCanPose)
            { SquareHandle = true, HandleSize = 14f };
        return MsTryBox("ms.seek", slider, 0f, PillHeight, out var box) ? box : slider;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MsPlayPanel()
    {
        const float pl = MsPlayW - MpPillInset, sl = MsStopW - MpPillInset;
        Func<string> play = MsPrimaryLabel, stop = () => L("ms.play.stop"), cancel = () => L("ms.play.cancel");
        return SectionPanel(() => L("ms.play.cap"), MsPlayCaptionHint,
            new RowElement(new HudElement[]
            {
                // Recessed during a count-in too; the Stop slot reads Cancel while counting or loading (same width).
                MpPillCell(new ConditionalElement(() => MsPrimaryEnabled,
                    MsBigPill(play, PrimaryFill, PrimaryText, MsPrimaryClick, pl, glyph: true),
                    MsBigRecessed(play, pl, glyph: true)), MsPlayW),
                MpPillCell(new ConditionalElement(() => _mpState == MpState.Loading || MpCounting,
                    MsBigPill(cancel, NeutralFill, NeutralText, MpCancelAny, sl),
                    new ConditionalElement(() => MpGroupActive,
                        MsBigPill(stop, NeutralFill, NeutralText, MpStopFromUser, sl), MsBigRecessed(stop, sl))), MsStopW),
            }, Gap: MpRowGap),
            new RowElement(new HudElement[]
            {
                new CellElement(MsTimeCell(), Width: MsTimeW),
                // Live box (fw 2.38+, .LiveBox.cs): the knob step re-batches only the box. The box brings its own
                // raycaster for the slider; the drop → seek is read from the mouse button (.Seek.cs), not the UI.
                new CellElement(MsSeekSlider(), Weight: 1f),
                new CellElement(new TextElement(MsLenLabel, Color: () => MutedColor(), Width: MsTimeW, Align: TextAlign.Right,
                    NoWrap: true), Width: MsTimeW),
            }, Gap: MpRowGap),
            MpFrameRow(),   // MotionStudio.FrameRow.cs
            new RowElement(new HudElement[]
            {
                TabChip("ms.play.loop", MpLoopW, () => _mpLoop, MpToggleLoop),
                TabChip("ms.play.hideWindow", MpHideWinW, () => _mpHideWin, MpToggleHideWin),
                new CellElement(new DropdownElement(() => _mpCountIdx, MpCountOptions, MpPickCountIn, Width: MpCountDropW)
                    { Style = DropdownStyle.Pill, CornerRadius = RoundRadius(PillHeight) }, Width: MpCountDropW),
            }, Gap: MpRowGap),
            MsRateRow(),    // "may look choppy" line, height reserved when empty (MotionStudio.RateWarn.cs)
            MsLinkRow());   // Developer Mode only: Maestro Link room code · Join / Leave · Start offset (MotionStudio.LinkUi.cs)
    }
}
