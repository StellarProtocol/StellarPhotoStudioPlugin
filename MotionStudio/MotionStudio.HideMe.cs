using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — HIDE ME (addendum "HIDE ME (eye button on the You row)", motion-player-APPROVED.md, user-approved
// 2026-11-18). The You row's blank pin slot is a 28×28 round EYE button: on = your whole model (body / outfit / weapon /
// mount) stops drawing ON YOUR SCREEN only, so you can watch the copies dance. Copies and clones are untouched; the
// nameplate stays (separate HUD mesh). No server call.
//
// How (Model-Rendering-Control.md — the game's own face-preview / photo-mode hide): ZModelHelper.SetRenderLayerMaskByRenderType(
// <your ZModel>, ZRenderingLayerUtils.RENDERING_LAYER_MASK_INVISIBLE, EModelRenderMask.All); DEFAULT to restore. The call
// and both masks are the ones MotionStudio.CloneShow.cs already binds (MpVisReady: compiled delegate; the masks
// read as PROPERTIES, INVISIBLE may be 0 so presence is checked, not the value).
// Streaming / an outfit or mount change resets the render layer, so it is re-asserted every MpHideEvery (0.35 s) from the
// 10 Hz tick BEFORE its idle early-out (it must hold with the window closed). Your model is looked up each pass (a few
// reflection reads ≈ 3/s, only while on): a cached ZModel could be a pooled one that now belongs to someone else.
// Stays on until pressed again — Stop does NOT unhide. Logout / dispose (MpShutdown) and leaving the world (phase ≠ World)
// restore DEFAULT and turn it off. Loading screens inside the world only pause the re-assert. Not persisted.
//   mphide on|off   probe: the same state as the button
internal sealed partial class MotionStudio
{
    private const float MpHideEvery = 0.35f;

    private bool _mpHideMe, _mpHideApplied;     // button state / INVISIBLE was sent at least once (restore needed)
    private float _mpHideNext;
    private bool _mpEyeHover;

    private string MpHideSuffix => _mpHideMe ? " · you hidden" : "";

    // "You" (accent bold) dimmed to ~55 % while hidden.
    private ColorRgba MpYouLabelColor()
    {
        var c = EnsureContrast(Menu.MenuAccent, TileColor(), 3f);
        return _mpHideMe ? Over(c with { A = 0.55f }, TileColor()) : c;
    }

    private void MpToggleHideMe() => MpSetHideMe(!_mpHideMe);

    private void MpSetHideMe(bool on)
    {
        if (on == _mpHideMe) return;
        _mpHideMe = on;
        if (on) { _mpHideNext = 0f; MpHideTick(); }
        else MpHideRestore();
        MsInfo($"[MotionStudio] hide me {(on ? "on" : "off")}");
        MpStatusDirty();
    }

    // 10 Hz (MpTickFn, before the idle early-out): one bool check while off.
    private void MpHideTick()
    {
        if (!_mpHideMe) return;
        if (_services.ClientState.Phase != GamePhase.World) { MpSetHideMe(false); return; }   // left the world: restore + off
        if (MpNow < _mpHideNext || !MpInWorld()) return;
        _mpHideNext = MpNow + MpHideEvery;
        MpHideApply(MpMaskInvisibleOrNull());
    }

    private uint? MpMaskInvisibleOrNull() => MpVisReady() ? _mpMaskInvisible : null;

    private void MpHideRestore()
    {
        if (!_mpHideApplied) return;
        _mpHideApplied = false;
        if (MpVisReady()) MpHideApply(_mpMaskDefault, restoring: true);
    }

    private void MpHideApply(uint? mask, bool restoring = false)
    {
        if (mask is not uint m) return;
        try
        {
            var ent = ApPlayerEntity();
            if (ent == null || ApGet(ent, "Model") is not { } model) return;
            _mpSetMaskByType!(model, m, MpAllRender);
            if (!restoring) _mpHideApplied = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] hide me {(restoring ? "restore" : "apply")}: {ApMsg(ex)}"); }
    }

    // Logout / dispose (MpShutdown — the model is still alive there).
    private void MpHideShutdown()
    {
        if (!_mpHideMe && !_mpHideApplied) return;
        _mpHideMe = false;
        MpHideRestore();
    }

    // ── the eye button (You row, the pin slot) ────────────────────────────────────────────────────────────────────
    // Same house round icon button as the pin (MotionStudio.StagePanel.cs): Bubble r13 → Selectable{Bare} → a 28 px
    // strut + a fixed 28-wide cell with the 16-unit glyph. Off = Neutral on the tile + eye; on = accent wash (.35) +
    // eye-off. Hover lifts either fill by Text@0.08.
    private ColorRgba MpEyeFill()
    {
        var f = _mpHideMe ? Over(Menu.MenuAccent with { A = 0.35f }, TileColor()) : MpTileDdFill();
        return _mpEyeHover ? Over(TextColor() with { A = 0.08f }, f) : f;
    }

    private HudElement MpEyeIcon() => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MpStagePinW),   // height strut
            new CellElement(new RowElement(new HudElement[] { new ImageElement(MpEyePng, MpPinGlyph, MpPinGlyph) { Live = true } },
                Gap: 0.01f, Justify: RowJustify.Center), Width: MpStagePinW),
        }, Gap: 0.01f, Justify: RowJustify.Center),
        OnClick: MpToggleHideMe)
    {
        Bare = true,
        OnHover = over => _mpEyeHover = over,
    })
    {
        FillColorFn = () => MpEyeFill(),
        CornerRadius = RoundRadius(MpStagePinW), PaddingX = 0f, PaddingY = 0f,
    };

    // Pre-drawn 16 / 24 px per state (tools/icons/gen-eye-icon.py); the SAME array comes back until the state or the
    // canvas scale changes (ImageElement.Live compares by reference).
    private float _mpEyeScale = -1f;
    private bool _mpEyeFor;
    private byte[]? _mpEyePicked;

    private byte[]? MpEyePng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpEyeScale && _mpEyeFor == _mpHideMe && _mpEyePicked != null) return _mpEyePicked;
        _mpEyeScale = scale;
        _mpEyeFor = _mpHideMe;
        string size = MpPinGlyph * scale <= 16.05f ? "16" : "24";
        return _mpEyePicked = CachedPng((_mpHideMe ? "eye-off-" : "eye-") + size + ".png") ?? _mpEyePicked;
    }
}
