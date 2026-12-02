namespace Stellar.PhotoStudio.Vmd;

// Standing-hip HEIGHT for a rig that isn't a player body (a local monster copy, Motion Player per-dancer rigs). The
// converter's hip rest normally comes from a game idle clip's Hip_J at t=0 (as_f/as_m_base_idle: player bodies only —
// its local position is relative to the PLAYER rig's hip parent, meaningless on a goblin or an ogre). For another rig the
// height is YOUR validated idle height scaled by the ratio of straight-leg hip heights (GameRig.StraightLegHipY):
//   y = yourIdleHipWorldY × target.StraightLeg / your.StraightLeg
// so a 3 m ogre stands ~3× higher and a 0.6 m goblin lower, and any constant bias of the straight-leg estimate (ankle,
// foot pitch) cancels in the ratio. The hip TRANSLATION scale (Retargeter.Scale = game leg / MMD leg) was already the
// target rig's own — only the rest height was player-derived.
internal static class HipHeight
{
    /// <summary>An idle clip with at least this share of its bones present on a rig is "this body's idle"
    /// (as_f_base_idle on the female rig: 237/241). Below it, the idle's hip position isn't trusted for that rig.</summary>
    public const double IdleCoverMin = 0.9;

    /// <summary>World hip height for `target`, scaled from `reference` (your rig) + its idle clip. null = something
    /// missing (no hip / legs on either rig, idle has no hip T) → caller falls back.</summary>
    public static double? Scaled(GameRig target, GameRig reference, byte[] refIdle, string hipName)
    {
        int rh = reference.Find(hipName);
        if (rh < 0) return null;
        double? ht = target.StraightLegHipY(hipName), hr = reference.StraightLegHipY(hipName);   // both on plain refPose
        if (ht is not { } t || hr is not { } r || r < 0.05) return null;
        var ip = ClipBlobReader.BoneLocalPosAtZero(refIdle, reference, rh);
        if (ip == null || reference.StandingHip(hipName, ip) is not { } sh) return null;
        reference.SetRest(rh, sh.Pos, sh.Rot);   // reference is a throwaway parse — mutating it is fine
        double yRef = reference.RestWPos[rh].Y;
        if (!(yRef > 0.05)) return null;
        return yRef * t / r;
    }
}
