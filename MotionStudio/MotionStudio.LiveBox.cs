using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — live boxes for the hot readouts (fw 2.38.0 LiveBoxElement, KB WindowBuilder-Patterns "LiveBoxElement").
// Without a box, every live text / value write while playing re-lays-out and re-batches the WHOLE 900 px window
// (.LiveUi.cs: `[UiPerf.Queues] top uiLayout StellarWindowCanvas/photostudio.motionstudio`). A box is a fixed-size layout
// + batch boundary: a change inside re-lays-out and redraws only the box. Boxed (each at the exact size it had before, so
// nothing moves): the PLAY time label 48×28, the timeline slider (fill × 28), the frame box 70×28 and the header status
// line (fill × 18). Four boxes = four extra draw batches; nothing else in the window changes per step of the live clock.
// Built at window build (cold).
internal sealed partial class MotionStudio
{
    // `child` in a fixed `w` × `h` live box (<= 0 = that axis from the parent). Clip off: every boxed element here fits its
    // box, and an unclipped box can never shave a knob, a rounded field edge or a descender (the box size stays fixed
    // either way).
    private static HudElement MsBox(string name, HudElement child, float w, float h) =>
        new LiveBoxElement(child, w, h) { Name = name, Clip = false };
}
