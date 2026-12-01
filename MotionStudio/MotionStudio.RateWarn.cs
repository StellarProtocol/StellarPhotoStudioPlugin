using System;
using System.Diagnostics;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the "may be choppy" line, PLAY panel last row (APPROVED 2026-12-02).
// ⭐ Since 12-02 the dancers, faces and MMD camera run once per rendered frame from the CameraManager.LateUpdate postfix
// (MotionStudio.FrameHook.cs) and no longer depend on the framework rate, so the line shows ONLY when that hook failed to
// install (MpLateFailed) and everything is on the fallback below. Otherwise the row stays an empty 32 px strut (the
// approved "granted" state: the window height never changes) and no rate is probed.
// Fallback: dancing asks for MpDriveHz (60)
// through IFramework.RequestUpdateRate (the MMD camera asks for MpCamHz through the same permission); without the user's
// per-plugin "Self-rate" permission the framework hands back an inert scope and the dancers are scrubbed at the plugin's
// normal rate (30 by default), which reads as choppy. The line says so and points at the fix:
//   [ amber "Dancing runs at {0} / s and may look choppy" … ] [ Caution "How to fix" 24 px ] [ ? ]
// Both the pill and the "?" open the shared help popover (help id 2, MotionStudio.FixesTip.cs). The framework exposes no
// plugin-callable way to open its Settings page, so the popover is text-only.
//
// Detection — the honest signal is the rate we ACTUALLY get, read synchronously (fw TickScheduler.EffectiveRateFor sums the
// held ramps on the spot, so EffectiveUpdateRateHz moves the moment a scope is taken or dropped):
//   holding a scope (drive or camera)  granted = EffectiveUpdateRateHz ≥ 55. This also catches the two ways a held scope
//                                      stops working: the user switching Self-rate to Off mid-song (the ramp is ignored, the
//                                      scope still says IsActive) and "Boost" (the framework force-releases every ramp after
//                                      a 10 s safety cap → IsActive flips false while we still hold it).
//   holding nothing                    rate already ≥ 55 (a per-plugin static rate) → granted; else a probe: take a 60 Hz
//                                      scope, read the rate, drop it. Off = the inert singleton (no allocation, no re-rate).
//                                      Granted = one RampScope + two master re-rates, so the 1 s re-check only probes while
//                                      the line SHOWS (the cheap inert case) — a granted idle result is kept until the next
//                                      open / Play all.
//   Boost                              looks granted to a probe, then dies 10 s into a song. A held scope seen going
//                                      inactive sets _msRateBoost: from then on the line stays up (a probe can't tell Boost
//                                      from Self-managed) until a held scope survives past the cap (= Self-managed now).
// Checked: window open, every drive start (Play all / Play from here / Resume), and ≤ 1 Hz while the window shows. Any
// throw = unknown = no line (never a false warning). No per-check allocation; the sentence is rebuilt only when the rate
// or the language changes.
internal sealed partial class MotionStudio
{
    private const int   MsRateOkHz = 55, MsRateHelpId = 2;
    private const float MsRateCheckSec = 1f, MsRateFixH = 24f, MsRateFixPadX = 10f;
    private const float MsRateTileH = MsRateFixH + 8f;   // 24 px pill + 4/4 padding = the row's reserved height (32)
    private static readonly long MsRateCapTicks = 12 * Stopwatch.Frequency;   // > the framework's 10 s Boost cap

    private bool _msRateWarn;          // the line shows
    private int _msRateHz;             // the rate it names
    private bool _msRateBoost;         // a held scope was force-released (Boost) — see the header
    private IUpdateRateScope? _msRateHeld;   // the held scope last looked at (identity only)
    private bool _msRateHeldActive;
    private long _msRateHeldSince;
    private float _msRateNextAt = -100f;
    private bool _msRateFixHover;

    // Window open / drive start: a full check (may probe). 10 Hz tick while shown: at most once a second.
    private void MsRateTick()
    {
        if (MpNow < _msRateNextAt) return;
        MsRateCheck(probeGranted: false);
    }

    private void MsRateCheck(bool probeGranted = true)
    {
        _msRateNextAt = MpNow + MsRateCheckSec;
        // Per-frame hook live, or not tried yet (it installs on the first Play): dancers, faces and camera don't depend on
        // the framework rate → no line, and no RequestUpdateRate probe (no idle cost). Only the fallback runs the check.
        if (!MpLateFailed) { _msRateWarn = false; _msRateHeld = null; return; }
        bool warn = false;
        try
        {
            var fw = _services.Framework;
            IUpdateRateScope? held = _mpDriveRate ?? _mpCamRate;
            int hz = fw.EffectiveUpdateRateHz;
            if (held != null)
            {
                long now = Stopwatch.GetTimestamp();
                bool active = held.IsActive;
                if (!ReferenceEquals(held, _msRateHeld)) { _msRateHeld = held; _msRateHeldActive = active; _msRateHeldSince = now; }
                if (_msRateHeldActive && !active) _msRateBoost = true;            // force-released under us = Boost
                else if (active && now - _msRateHeldSince > MsRateCapTicks) _msRateBoost = false;   // outlived the cap
                _msRateHeldActive = active;
                if (hz < MsRateOkHz) { warn = true; _msRateHz = hz; }
                else warn = _msRateBoost && active;   // Boost's first 10 s: smooth now, choppy soon — keep the last rate
            }
            else
            {
                _msRateHeld = null;
                if (hz >= MsRateOkHz) warn = false;
                else if (_msRateBoost) { warn = true; _msRateHz = hz; }
                else if (!_msRateWarn && !probeGranted) warn = false;   // last idle result was granted: keep it, no probe
                else
                {
                    using var probe = fw.RequestUpdateRate(MpDriveHz);   // inert singleton when not granted
                    warn = fw.EffectiveUpdateRateHz < MsRateOkHz;
                    _msRateHz = hz;
                }
            }
        }
        catch { warn = false; }   // unknown → no line
        _msRateWarn = warn && _msRateHz > 0;
    }

    // ── text ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private int _msRateTextHz = -1, _msRateTextGen = int.MinValue;
    private string _msRateText = "";

    private string MsRateText()
    {
        if (_msRateTextHz == _msRateHz && _msRateTextGen == _msLangGen) return _msRateText;
        _msRateTextHz = _msRateHz; _msRateTextGen = _msLangGen;
        return _msRateText = LF("ms.rate.warn", Inv(_msRateHz));
    }

    // ── colours (theme-live Caution, Stellar-Design-Language §3) ──────────────────────────────────────────────────
    private ColorRgba MsCaution() => _services.Theme.Colors.Caution;   // IThemeStatusColors (Menu here is the menu-only view)
    private ColorRgba MsRateTileFill() => Over(MsCaution() with { A = 0.14f }, PanelColor());
    private ColorRgba MsRateFixFill() => _msRateFixHover || MpfTipOpenFor(MsRateHelpId)
        ? Over(MsCaution() with { A = 0.30f }, MsRateTileFill())
        : Over(MsCaution() with { A = 0.18f }, MsRateTileFill());
    private ColorRgba MsRateAmber(ColorRgba behind) => EnsureContrast(MsCaution(), behind, PillMinContrast);

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Sits DIRECTLY in the panel's Column, never in a Row (in-game 26c9fe5: inside Row → Cond → Cell the tile hugged a
    // ~135 px box and the sentence spilled out under the pill). A BubbleElement content-HUGS (preferredWidth = its
    // child's natural width, flexibleWidth 0 — WindowBuilder-Patterns §BubbleElement) and a Cond in a Row is flexibleWidth
    // 0 too, so nothing stretched it, and the fill text's 1 px natural width made the hug tiny. A Column force-expands
    // both the Cond and the bubble to the panel width. Inside, the Row is wrapped in a Column so it is stretched to the
    // tile's inner width and the weighted MsFill cell gets the real leftover (the text is clipped there).
    // Else = a 32 px strut: the row's height is reserved in both states, so the window never moves.
    private HudElement MsRateRow() => new ConditionalElement(() => _msRateWarn,
        new BubbleElement(new ColumnElement(new HudElement[]
        {
            new RowElement(new HudElement[]
            {
                new SpacerElement(4f, MsRateFixH),   // + the bubble's 4 = the tile's 8 px left padding
                MsFill(new TextElement(MsRateText, Color: () => MsRateAmber(MsRateTileFill()), FontSize: 12)),
                MsRateFixPill(),   // natural width: the label is never cut (the sentence ellipsizes instead)
                MpfHelpButton(MsRateHelpId, "ms.rate.help.title", "ms.rate.help.sub", "ms.rate.help.body"),
            }, Gap: 6f),
        }, Gap: 0.01f))
        {
            FillColorFn = () => MsRateTileFill(), CornerRadius = 6f, PaddingX = 4f, PaddingY = 4f,
        },
        new SpacerElement(0f, MsRateTileH));

    // 24 px Caution pill (r11, bold 12). Bare selectable (no 4 px padding, no tint flash): the strut sets the height.
    private HudElement MsRateFixPill() => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(MsRateFixPadX, MsRateFixH),
            new TextElement(() => L("ms.rate.fix"), Color: () => MsRateAmber(MsRateFixFill()), NoWrap: true, FontSize: 12)
                { Bold = true, CenterCaps = true },
            new SpacerElement(MsRateFixPadX, MsRateFixH),
        }, Gap: 0.01f, Justify: RowJustify.Center),
        OnClick: () => { })   // the work is in OnClickWithRect (the popover anchors under the pill)
    {
        Bare = true,
        OnHover = over => _msRateFixHover = over,
        OnClickWithRect = r => MpfToggleTip(MsRateHelpId, "ms.rate.help.title", "ms.rate.help.sub", "ms.rate.help.body", r),
    })
    {
        FillColorFn = () => MsRateFixFill(), CornerRadius = RoundRadius(MsRateFixH), PaddingX = 0f, PaddingY = 0f,
    };
}
