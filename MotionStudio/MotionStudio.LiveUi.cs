using System;

namespace Stellar.PhotoStudio;

// Motion Studio — what the window shows WHILE PLAYING (time label, frame box, timeline knob, header time), at one shared
// cadence (Plugin-Performance-Rules.md §5).
//
// Why: frametime spikes while a song played with the window up, gone with Hide window ON (user 12-02). Each visible
// apply changed the time label + frame box + knob + header every 0.1 s, and every changed text costs the WHOLE window:
//   • a uGUI Text change dirties layout up to the window root (every builder element is a layout group, so nothing stops
//     the climb) → a full re-layout of the 900 px window + a re-batch of its canvas (`[UiPerf.Queues] top uiLayout
//     StellarWindowCanvas/photostudio.motionstudio` on every sampled apply frame);
//   • the time label sat inside the PLAY SectionPanel BubbleElement, so each change also re-measured that bubble
//     (ForceRebuildLayoutImmediate of the whole PLAY panel + 2 settle measures → `bubbleMeasure` ~6/s, apply 1.4–2.6 ms).
// Fixes: (1) one quantized "live time" sampled from the shared clock at MsLiveHz, so ALL live values change in the SAME
// apply, at most MsLiveHz times a second (one re-layout per step, not one per value); (2) the knob also moves only when it
// would move ≥ 1 px; (3) the time label sits in its own transparent fixed-width bubble (.PlayPanel.cs) — that tiny bubble
// re-measures, its width never changes, so the PLAY panel's bubble is never dirtied; (4) the header line is rebuilt in
// the same apply as the label (MsLiveStatus), not on the 10 Hz tick that may land one apply later. (5) fw 2.38+: the
// four readouts this clock writes (time label, timeline slider, frame box, header status) sit in LiveBoxElements
// (.LiveBox.cs), so a step re-lays-out / re-batches only those boxes, never the window — on 2.37 (1)–(4) still apply.
// The dancers, faces, music and camera never read this: they keep the exact clock (MpSharedT) every frame.
internal sealed partial class MotionStudio
{
    // 5 steps a second: the "0:12.4" label still shows tenths (it steps .0 .2 .4 …), the knob / frame box follow.
    private const int MsLiveHz = 5;
    // Timeline slider track in canvas units: PLAY inner 376 − two 48 time cells − two 8 gaps (MotionStudio.PlayPanel.cs).
    private const float MsTimelinePx = MsRightInner - 2f * MsTimeW - 2f * MpRowGap;

    private float _msSlShown = -1f;   // last knob value handed out while playing (-1 = re-seed)

    // Quantized step of the shared clock while playing (−1 otherwise). Integer, so every reader in one apply agrees.
    private int MsLiveStep() => _mpState == MpState.Playing ? (int)(MpSharedT() * MsLiveHz) : -1;

    // Seconds the window shows: playing → the start of the current step; paused → the held time (exact).
    private float MsLiveT()
    {
        if (_mpState != MpState.Playing) return MpSharedT();
        return MsLiveStep() / (float)MsLiveHz;
    }

    // Timeline knob while playing and untouched: the live time, written only when it moves ≥ 1 px.
    private float MsLiveKnob(float len)
    {
        float v = MsLiveT() / len;
        if (_msSlShown < 0f || MathF.Abs(v - _msSlShown) * MsTimelinePx >= 1f) { _msSlShown = v; MsUiCount(ref _msUiKnob); }
        return _msSlShown;
    }

    // Header line while playing: rebuilt in the apply whose step changed (the status Func polls this), so the header
    // and the time label change together. Other states keep the tick-driven MpUpdateStatus.
    private int _msStatusStep = -1;

    private string MsLiveStatus()
    {
        if (_mpState == MpState.Playing && MsLiveStep() != _msStatusStep) MpUpdateStatus();
        return _mpStatus;
    }

    // ── steady baseline for live numbers ──────────────────────────────────────────────────────────────────────────
    // Every framework window Text has alignByGeometry = true (WindowBuilder.BuildText): it centres each string on ITS
    // OWN ink box, so "0:11.1" (flat-topped 1s) and "0:10.8" (round 0/8 overshoot) sit a fraction of a pixel apart and
    // the pixel-snapped label hops up and down as it counts (user 12-02). TextElement has no switch for it, so a fully
    // transparent "|" rides along: its box (ascender to descender) contains every digit's, so the union — and with it
    // the vertical centre — is the same for every string. Trailing on a left-aligned label, leading on a right-aligned
    // one, so the visible edge it aligns to is unchanged. The fixed Width stays the layout size (LayoutElement wins over
    // the Text's own preferred width), and the overflow is invisible. Rich text is on for window Texts (uGUI default).
    private const string MsInkPad = "<color=#00000000>|</color>";

    private sealed class MsSteadyText { public string? Of; public string Text = ""; }

    private static string MsSteady(MsSteadyText c, string s, bool right)
    {
        if (!ReferenceEquals(c.Of, s)) { c.Of = s; c.Text = right ? MsInkPad + s : s + MsInkPad; }
        return c.Text;
    }

    // ── diagnostics: live-UI writes per second while playing (Stellar diagnostics only) ──────────────────────────
    // A "write" = a value that differs from the last one handed to the window, i.e. a binding that redraws. Logged as
    // [MsUiPerf] every ~10 s of playback with the window shown; when diagnostics are off each count is one bool check.
    private int _msUiTime, _msUiFrame, _msUiKnob, _msUiStatus, _msUiPolls;
    private float _msUiFrom = -1f;

    private static void MsUiCount(ref int n) { if (MsDiag) n++; }

    // From the 10 Hz tick, window shown.
    private void MsUiPerfTick()
    {
        if (!MsDiag || _mpState != MpState.Playing) { _msUiFrom = -1f; return; }
        float now = MpNow;
        if (_msUiFrom < 0f) { _msUiFrom = now; _msUiTime = _msUiFrame = _msUiKnob = _msUiStatus = _msUiPolls = 0; return; }
        float span = now - _msUiFrom;
        if (span < 10f) return;
        _services.Log.Info($"[MsUiPerf] {span:0.0}s playing, window shown: writes/s time={_msUiTime / span:0.0} " +
                           $"frame={_msUiFrame / span:0.0} knob={_msUiKnob / span:0.0} header={_msUiStatus / span:0.0} " +
                           $"(time polls/s={_msUiPolls / span:0.0}, live step {MsLiveHz} Hz)");
        _msUiFrom = now;
        _msUiTime = _msUiFrame = _msUiKnob = _msUiStatus = _msUiPolls = 0;
    }
}
