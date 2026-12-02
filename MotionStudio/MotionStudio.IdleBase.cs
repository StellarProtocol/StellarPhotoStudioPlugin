using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — Stop on a Clone player / monster, take 3 (ECS-Animation-Rukhanka.md): the two pieces .ReleaseIdle.cs
// leans on when the landing snapshot is missing.
//
// 1. Landing retry. Right at MpCloneInsert / MpMonInsert the dancer's L0 src state often has NO clip yet (live:
//    "L0 src state 0 has no clip" for both clones) — the game hasn't run its idle state for the new model. So a "landed"
//    miss arms a retry: each 250 ms engine poll re-reads L0 (quiet) until it has a clip, the dancer is laid (the first lay
//    snapshots itself) or 2 s passed (logged once). Cost while armed: ≤ 20 dancer checks + one raw layer read each per
//    250 ms, for ≤ 2 s after an add; idle cost = one bool read.
//
// 2. Base-idle fallback. No valid snapshot at Stop → replay the game's own body idle, as_f_base_idle / as_m_base_idle
//    (the clips the VMD converter already loads for the standing hip; Engine.Vmd.cs now KEEPS them held for the session
//    so their pointers stay valid here). Which one: the same test the converter uses to pick the idle — the clip whose
//    bone hashes resolve best on the dancer's OWN rig (a body type's clip carries its own hair / cloth bones) — and only
//    if it covers ≥ HipHeight.IdleCoverMin (90 %) of the clip's bones: a monster rig gets no human idle. The pick is
//    cached per rig (first 16 rig bytes = the _mpRigHash key form), so 20 same-body clones cost one parse. Cold (Stop).
//    The blob is the GAME's (FromLoad): played by a raw PlayClip, never recorded in _apLayerClip, never released here.
internal sealed partial class MotionStudio
{
    private const float MpIdleRetryFor = 2f;   // s after landing that the snapshot is retried
    private bool _mpIdleRetryAny;              // some dancer has IdleRetryUntil > 0 (EnginePoll gate)
    private readonly Dictionary<string, string?> _mpRigBaseIdle = new(StringComparer.Ordinal);   // rig key → base idle name / null

    private void MpIdleRetryArm(MpDancer d)
    {
        d.IdleRetryUntil = MpNow + MpIdleRetryFor;
        _mpIdleRetryAny = true;
    }

    // EnginePoll (250 ms), only while _mpIdleRetryAny.
    private void MpIdleRetryTick()
    {
        bool any = false;
        for (int i = 1; i <= _mpCopyCount; i++)
        {
            if (_mpDancers[i] is not { IdleRetryUntil: > 0 } d) continue;
            if (d.Laid || d.IdleClip != 0) { d.IdleRetryUntil = 0; continue; }   // the first lay took over
            if (MpIdleSnap(d, "landed, retry", quiet: true)) continue;
            if (d.IdleRetryUntil == 0) continue;   // OUR clip already (logged) — stop
            if (MpNow >= d.IdleRetryUntil)
            {
                d.IdleRetryUntil = 0;
                MpStageLog($"idle snap (landed, retry) {d.Label} uid={d.Uid}: still no idle clip after {MpIdleRetryFor:0} s — " +
                           "first lay tries again, Stop falls back to the base idle");
                continue;
            }
            any = true;
        }
        _mpIdleRetryAny = any;
    }

    // Start LoadClip for the base idles we don't hold yet (a clip restored from the cache may never have run a conversion
    // this session). Landed only — cold. Already held / already loading → nothing.
    private void MpBaseIdleEnsure()
    {
        foreach (var n in ApVmdIdleDefault)
        {
            if (_apClips.ContainsKey(n)) continue;
            bool loading = false;
            foreach (var l in _apClipLoads) if (l.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) loading = true;
            if (!loading) ApClipLoadStart(n);
        }
    }

    // The held base idle matching the dancer's body → its root, else 0 + why.
    private long MpBaseIdleClip(MpDancer d, out string why)
    {
        try
        {
            var rig = ApRigBlobCopyUid(d.Uid);
            if (rig == null || rig.Length < 16) { why = "dancer rig not readable"; return 0; }
            string key = Convert.ToHexString(rig, 0, 16);
            if (!_mpRigBaseIdle.TryGetValue(key, out var name))
            {
                name = MpBaseIdlePick(rig, out var how);
                // Only a definite answer is cached; "not held yet" may resolve once the LoadClip lands.
                if (name != null || how.StartsWith("not a player body", StringComparison.Ordinal)) _mpRigBaseIdle[key] = name;
                MpStageLog($"base idle for rig {MpRigShort(key)} ({d.Label}): {how}");
                if (name == null) { why = how; return 0; }
            }
            if (name == null) { why = "not a player body (cached)"; return 0; }
            if (!_apClips.TryGetValue(name, out var c) || c.Root == IntPtr.Zero) { why = name + " not held"; return 0; }
            long p = (long)c.Root;
            if (!MpIdleHeader(p, out _, out _, out _, out var bad)) { why = name + " fails the blob gate (" + bad + ")"; return 0; }
            why = "base idle " + (name.StartsWith("as_m_", StringComparison.OrdinalIgnoreCase) ? "m" : "f") + " (" + name + ")";
            return p;
        }
        catch (Exception ex) { why = "base idle threw " + ApMsg(ex); return 0; }
    }

    // Converter's idle test on the dancer's rig: best RigCoverage among the held base idles, ≥ 90 % of the clip's bones.
    private string? MpBaseIdlePick(byte[] rigBytes, out string how)
    {
        var rig = GameRig.FromBlob(rigBytes, ApRigNames());
        string? best = null;
        int bestHit = -1, bestTotal = 0;
        var sb = new System.Text.StringBuilder();
        foreach (var n in ApVmdIdleDefault)
        {
            if (!_apClips.ContainsKey(n)) { sb.Append(' ').Append(n).Append(" not held;"); continue; }
            var bytes = ApClipBytes(n, false);
            if (bytes == null) { sb.Append(' ').Append(n).Append(" unreadable;"); continue; }
            var (hit, total) = ClipBlobReader.RigCoverage(bytes, rig);
            sb.Append(' ').Append(n).Append(' ').Append(hit.ToString(CultureInfo.InvariantCulture)).Append('/')
              .Append(total.ToString(CultureInfo.InvariantCulture)).Append(';');
            if (hit > bestHit) { best = n; bestHit = hit; bestTotal = total; }
        }
        if (best == null) { how = "not held yet —" + sb; return null; }
        if (bestTotal <= 0 || bestHit < HipHeight.IdleCoverMin * bestTotal) { how = "not a player body —" + sb; return null; }
        how = best + " —" + sb;
        return best;
    }
}
