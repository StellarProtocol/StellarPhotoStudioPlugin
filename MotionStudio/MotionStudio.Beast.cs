using System;
using System.Collections.Generic;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — BEASTS ON FOUR LEGS (`mpbeast stand|four`). A beast = a dancer rig with the full named body chain whose
// Hip_J→Head_J rest direction is > 45° off its up (Vmd/BeastPose.cs: tier B Foxen / boar / Nappo, front legs = the
// Arm chain). stand (default) = the old behaviour: stood up on its hind legs like a human, clips byte-identical. four = it
// keeps its own horizontal pose: MMD legs → hind legs, MMD arms → front legs, spine/neck/head deltas, hip bob + twist only.
// Manual switch (Rule 12), persisted. Cache key: + "|beast <mode>" ONLY for a dancer whose rig is a beast (_mpBeastRigs,
// filled by MpCollectRigs at Play all) — every other key is unchanged. Snapshotted onto the need with its key (MpBeginLoad).
internal sealed partial class MotionStudio
{
    private const string MpBeastKeyCfg = "motionstudio_beast_mode";

    private bool _mpBeastFour;
    private readonly HashSet<string> _mpBeastRigs = new(StringComparer.Ordinal);   // rig hashes detected as beasts, last Play all

    // From InitMpFixes (plugin load).
    private void InitMpBeast() => _mpBeastFour = string.Equals(_cfg.Get<string>(MpBeastKeyCfg, "stand"), "four", StringComparison.OrdinalIgnoreCase);

    private string MpBeastMode => _mpBeastFour ? "four" : "stand";

    // MpClipKey suffix: "" unless the rig is a beast.
    private string MpBeastKey(string rigHash) => _mpBeastRigs.Contains(rigHash) ? "|beast " + MpBeastMode : "";

    // ONE setter for the probe and the Add monster Beasts switch (MotionStudio.MonsterWindow.cs): persisted at once,
    // applies on the next Play all (the cache key changes, so beast dancers re-convert).
    private void MpBeastSet(bool four)
    {
        _mpBeastFour = four;
        _cfg.Set<string>(MpBeastKeyCfg, MpBeastMode);
        _cfg.Save();
    }
}
