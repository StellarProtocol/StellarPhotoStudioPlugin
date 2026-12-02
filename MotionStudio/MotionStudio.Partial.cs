using System;
using System.Collections.Generic;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — PARTIAL BODY converter modes ("Moves partly" dancers: a monster that can't be stood up, VmdConverter
// partial). The F frame the converter conjugates the MMD deltas by (Vmd\Retarget.cs):
//   up    auto — which way is UP in the rig's rest (PartialUp). auto = rig +Y unless the head-based up
//         (mid(L_Arm_J,R_Arm_J)→Head_J) is > 60° off it. Arachnocrab 08FCE6BC (11-30): head-based up was 42° off +Y — the
//         crab's head sits in front of its claw roots, its rest is already Y-up, and tilting by it looked "still weird".
//   align on — arm chains (and shape legs) stance-aligned into the MMD stance.
//   legs  alternate — a partial rig WITHOUT named leg chains (arachnocrab: 8 unknown-hash legs) gets its legs found by
//         SHAPE (Vmd\ShapeLegs.cs); the front pair copies the MMD legs, the others alternate (gait-like: pair 2 the
//         opposite side, pair 3 the same side, …).
// In the Experiment plugin these were switchable by the `mppartial` / `mplegs` research probe only; Motion Studio keeps
// the probe's defaults as constants (no UI ever set them).
// Cache key: + "|partial up <rule> align <on|off>" (+ " legs <mode>" for a rig with shape legs, _mpShapeLegRigs) ONLY for
// a dancer whose rig converts in partial mode (_mpPartialRigs, filled by MpCollectRigs at Play all) — full-body keys are
// unchanged. Per frame: nothing.
internal sealed partial class MotionStudio
{
    private const PartialUp _mpPartialUp = PartialUp.Auto;
    private const bool _mpPartialAlign = true;
    private const LegFollow _mpLegFollow = LegFollow.Alternate;
    private readonly HashSet<string> _mpPartialRigs = new(StringComparer.Ordinal);    // rig hashes converting in partial mode
    private readonly HashSet<string> _mpShapeLegRigs = new(StringComparer.Ordinal);   // … of those, with legs found by shape

    private const string MpPartialModes = "up auto align on";
    private const string MpLegMode = "alternate";

    // MpClipKey suffix: "" for a full-body rig (keys unchanged), the explicit modes for a partial one.
    private string MpPartialKey(string rigHash) =>
        !_mpPartialRigs.Contains(rigHash) ? "" : "|partial " + MpPartialModes + (_mpShapeLegRigs.Contains(rigHash) ? " legs " + MpLegMode : "");
}
