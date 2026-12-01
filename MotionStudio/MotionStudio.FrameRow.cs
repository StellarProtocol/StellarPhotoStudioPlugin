using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — PLAY row 3 (approved addendum EXACT FRAME row + FREEZE/RESUME toggle, 2026-11-19; redesign §1):
//   [‹ 28] [frame box 70] [› 28] muted "frame" (+ " · 60 fps" for a 60 FPS file) … right-aligned ONE 120 px toggle pill:
//   "Freeze here" (Neutral) while playing / "Resume" (Primary) while frozen / recessed "Freeze here" with no group.
// It replaced the old [Freeze here][Resume] pair: same 28 px row, so the window keeps its height.
//
// Frame box = the exact MMD frame of the group's reference file (Start offset included, so it equals MMD's timeline):
// abs frame = _mpGroupStart + rel·fps, fps = _mpGroupFps (You's / the first dancer's file, 30 or 60 — .Fps.cs). Live while
// playing; the string is rebuilt only when the frame number changes, and only when the window polls it (UI rate), never
// per game frame. Typing + Enter → while playing, everyone (dancers, music, the MMD camera) jumps to that frame and plays
// on (MsSeekTo, MotionStudio.Seek.cs); while frozen, everyone freezes exactly on it (MpFreezeAt). No group → the box shows
// the part's start frame, locked.
// Typing vs the live re-seed: InputElement re-seeds the field whenever Get() changes, so from the first keystroke Get
// returns the TYPED text (held until submit) instead of the live frame. OnChange ignores the echo of our own seed. The
// framework calls Submit on Enter AND on blur; a submit with nothing typed is ignored, a typed one applies either way.
//
// ‹ / › = one frame back / forward: frozen → re-posed there; playing → everyone jumps one frame and plays on (MsSeekTo).
// Round icon buttons: 28×28 Bubble r13 (RoundRadius) → Selectable{Bare}, Neutral fill on the panel, hover lighter; their
// recessed twin while no group is on stage. Glyphs are plain-text "‹" / "›" ("›" renders in the game font, KB §6).
internal sealed partial class MotionStudio
{
    private const float MpFrBoxW = 70f, MpFrStepW = 28f, MpFrToggleW = 120f;

    private int _mpFrBoxKey = int.MinValue;
    private string _mpFrBoxText = "";
    private bool _mpFrEditing;
    private string _mpFrEdit = "";
    private readonly bool[] _mpFrStepHover = new bool[2];   // 0 = ‹, 1 = ›

    // ── frame box ─────────────────────────────────────────────────────────────────────────────────────────────────
    private int MpFrameNow() =>
        MpGroupActive ? _mpGroupStart + (int)MathF.Round(MpSharedT() * _mpGroupFps) : (_mpPartLast > 0 ? _mpStart : 0);

    private string MpFrameBoxGet()
    {
        if (_mpFrEditing)
        {
            if (MpGroupActive) return _mpFrEdit;
            _mpFrEditing = false;   // the group ended while typing: back to the live value
        }
        int f = MpFrameNow();
        if (f != _mpFrBoxKey) { _mpFrBoxKey = f; _mpFrBoxText = f.ToString(CultureInfo.InvariantCulture); }
        return _mpFrBoxText;
    }

    private void MpFrameBoxChange(string? s)
    {
        s ??= "";
        if (!MpGroupActive || (!_mpFrEditing && s == _mpFrBoxText)) return;   // locked, or the echo of our own seed
        _mpFrEditing = true;
        _mpFrEdit = s;
    }

    private void MpFrameBoxSubmit(string? s)
    {
        if (!_mpFrEditing) return;   // blur / Enter with nothing typed
        _mpFrEditing = false;
        _mpFrBoxKey = int.MinValue;  // re-seed the live value next poll
        if (int.TryParse((s ?? _mpFrEdit).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int frame))
            MpFrameJump(frame);
    }

    // Absolute frame `frame` (clamped to the part on stage): playing → everyone jumps there and plays on; frozen → freezes on it.
    private void MpFrameJump(int frame)
    {
        if (!MpGroupActive) return;
        int rel = Math.Clamp(frame - _mpGroupStart, 0, _mpGroupEnd - _mpGroupStart);
        if (_mpState == MpState.Playing) { MsSeekTo(rel / (float)_mpGroupFps, "frame box"); return; }
        MpFreezeAt(rel / (float)_mpGroupFps);
        MpStageLog($"frame box: frozen on frame {_mpGroupStart + rel} ({_mpGroupFps} fps)");
    }

    // ‹ / ›: one frame back / forward from the current one (held at the part's ends) — playing: a seek, frozen: a re-pose.
    private void MpFrameStep(int dir)
    {
        if (!MpGroupActive) return;
        bool playing = _mpState == MpState.Playing;
        int cur = (int)MathF.Round((playing ? MpSharedT() : _mpFrozenT) * _mpGroupFps);
        int next = Math.Clamp(cur + dir, 0, _mpGroupEnd - _mpGroupStart);
        if (next == cur) return;
        if (playing) MsSeekTo(next / (float)_mpGroupFps, dir < 0 ? "‹" : "›");
        else MpFreezeAt(next / (float)_mpGroupFps);
    }

    // "frame" / "frame · 60 fps" — two cached strings per language.
    private string _msFrameText = "", _msFrameText60 = "";
    private int _msFrameGen = int.MinValue;

    private string MpFrameFpsText()
    {
        if (_msFrameGen != _msLangGen)
        {
            _msFrameGen = _msLangGen;
            _msFrameText = L("ms.frame");
            _msFrameText60 = _msFrameText + " · " + L("ms.frame.fps60");
        }
        return MpBoxFps == 60 ? _msFrameText60 : _msFrameText;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MpFrameRow()
    {
        const float tw = MpFrToggleW - MpPillInset;   // 96 px label box: "Freeze here" bold 13 ≈ 82 px (house: label + 24)
        return new RowElement(new HudElement[]
        {
            MpFrameStepBtn(0, "‹", -1),
            new CellElement(new InputElement(MpFrameBoxGet, MpFrameBoxSubmit, MpFrBoxW, MpFrameBoxChange)
                { SingleLine = true, Locked = () => !MpGroupActive }, Width: MpFrBoxW),
            MpFrameStepBtn(1, "›", +1),
            MsFill(new TextElement(MpFrameFpsText, Color: () => MutedColor())),   // fills the rest: the pill sits at the right edge
            MpPillCell(new ConditionalElement(() => _mpState == MpState.Frozen,
                PrimaryButton(() => L("ms.play.resume"), MpResume, tw),
                PillOrRecessed(() => MpGroupActive, NeutralButton(() => L("ms.play.freeze"), MpFreeze, tw),
                    () => L("ms.play.freeze"), PanelColor, tw)), MpFrToggleW),
        }, Gap: MpRowGap);
    }

    // House round icon button (28×28, r13) or its recessed twin while no group is on stage.
    private HudElement MpFrameStepBtn(int k, string glyph, int dir) => new CellElement(new ConditionalElement(
        () => MpGroupActive,
        new BubbleElement(new SelectableElement(MpFrameGlyphRow(glyph, () => NeutralText()),
            OnClick: () => MpFrameStep(dir))
        {
            Bare = true,   // the hover is the round fill, no square wash
            OnHover = over => _mpFrStepHover[k] = over,
        })
        {
            FillColorFn = () => _mpFrStepHover[k] ? Over(TextColor() with { A = 0.08f }, NeutralFill()) : NeutralFill(),
            CornerRadius = RoundRadius(MpFrStepW), PaddingX = 0f, PaddingY = 0f, MaxWidth = MpFrStepW,
        },
        new BubbleElement(MpFrameGlyphRow(glyph, () => RecessedLabel(PanelColor())))
        {
            FillColorFn = () => RecessShade, CornerRadius = RoundRadius(MpFrStepW), PaddingX = 0f, PaddingY = 0f,
            MaxWidth = MpFrStepW,
        }), Width: MpFrStepW);

    private static HudElement MpFrameGlyphRow(string glyph, Func<ColorRgba> color) => new RowElement(new HudElement[]
    {
        new SpacerElement(0f, MpFrStepW),   // height strut: the bubble is exactly 28 high
        new TextElement(() => glyph, Color: () => color(), Width: MpFrStepW, Align: TextAlign.Center, NoWrap: true),   // plain 14 px: bold glyphs are untrusted (KB §6)
    }, Gap: 0.01f, Justify: RowJustify.Center);
}
