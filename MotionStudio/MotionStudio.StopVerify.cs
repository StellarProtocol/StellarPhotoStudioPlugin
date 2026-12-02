using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.PhotoStudio;

// Motion Studio — Stop, take 4: VERIFY every dancer after its release (ECS-Animation-Rukhanka.md "Stop … take 4").
//
// Live 2026-12-02 (Babel): Clone players now went back to idle (take 3), but a PHOTO COPY of you (a saved line-up's
// kind "copy") kept dancing — its stop line said "reset action ok · current ok (AnimCompBase)", yet `mpmouth stage`
// showed its L0 src clip0 = `OURS mp5` at norm 0.029. So the PlayCurrentState hand-back is not reliable on photo copies
// either [inferred: it re-plays the CURRENT L0 state — which is our clip — from the start, hence "dancing on"]. Two parts:
//   1. Every non-You dancer now gets the landing idle snapshot + the idle replay at Stop (.ReleaseIdle.cs), photo copies
//      included (a photo copy snaps when it turns ready, MpCheckReady).
//   2. This file: right after Stop / let-go released a dancer with a reset, read its body L0 src clip (MpL0Clip, the
//      raw layer reader, .LayerRead.cs) and again ≥ 0.3 s later (engine poll). Still one of OUR clips → replay the idle
//      (MpRestoreIdleClip: landing snapshot → held base idle of its rig → your L0 clip if same rig). You (row 0) is only
//      checked and logged — the game drives your entity, a restore there would fight it.
//   The immediate read skips the restore when the release already sent the idle PlayClip (it may only apply on the next
//   ECS update — logged, the delayed read decides). A dancer that was re-laid in between (a new Play all / pose) or left
//   the stage is skipped (a POSE panel person wearing a pose file — MpDancer.PoseFile, .Pose.cs — is never on the stage
//   list and is verified all the same). Cold: one raw layer read per released dancer, twice; the poll costs one bool while idle.
internal sealed partial class MotionStudio
{
    private const float MpVerifyAfter = 0.3f;   // s after the release for the second read
    private readonly List<(MpDancer D, uint Uid, float Due)> _mpVerify = new();
    private bool _mpVerifyAny;                  // EnginePoll gate
    private bool _mpIdleSent;                   // MpRestoreIdleClip sent its PlayClip during the current release

    // MpDancerLetGo, after a release WITH reset. idleSent = the release's own idle PlayClip went out.
    private void MpStopVerify(MpDancer d, bool idleSent)
    {
        if (d.Uid == 0) return;
        MpVerifyL0(d, d.Uid, MpVerifyName(d), "now", restore: !idleSent);
        _mpVerify.Add((d, d.Uid, MpNow + MpVerifyAfter));
        _mpVerifyAny = true;
    }

    // EnginePoll (250 ms), only while _mpVerifyAny.
    private void MpStopVerifyTick()
    {
        for (int i = _mpVerify.Count - 1; i >= 0; i--)
        {
            var (d, uid, due) = _mpVerify[i];
            if (MpNow < due) continue;
            _mpVerify.RemoveAt(i);
            string name = MpVerifyName(d);
            if (!d.PoseFile && !MpOnStageList(d)) MpStageLog($"stop verify {name} (+{MpVerifyAfter:0.0} s): skipped — dancer left the stage");
            else if (d.Uid != uid) MpStageLog($"stop verify {name} (+{MpVerifyAfter:0.0} s): skipped — uid {uid} -> {d.Uid}");
            else if (PsWearsUid(uid)) MpStageLog($"stop verify {name} (+{MpVerifyAfter:0.0} s): skipped — wears a pose file now (.Pose.cs)");
            else if (d.Laid || d.Clip != null) MpStageLog($"stop verify {name} (+{MpVerifyAfter:0.0} s): skipped — on stage again (new group)");
            else MpVerifyL0(d, uid, name, "+" + MpVerifyAfter.ToString("0.0", CultureInfo.InvariantCulture) + " s", restore: true);
        }
        _mpVerifyAny = _mpVerify.Count > 0;
    }

    private void MpVerifyL0(MpDancer d, uint uid, string name, string when, bool restore)
    {
        long p;
        string why;
        try { p = MpL0Clip(uid, out _, out why); }
        catch (Exception ex) { MpStageLog($"stop verify {name} ({when}): L0 read threw {ApMsg(ex)}"); return; }
        if (p == 0) { MpStageLog($"stop verify {name} ({when}): L0 not read — {why}"); return; }
        string norm = MpL0Norm(uid);
        if (!MpIsOurClip(p))
        {
            string tag = MpHeldTag(p);
            MpStageLog($"stop verify {name} ({when}): ok (L0 = 0x{p:X}{(tag.Length > 0 ? tag : " game clip")}{norm})");
            return;
        }
        string ours = MpOurClipName(p);
        if (d.IsYou)
        {
            MpStageLog($"stop verify {name} ({when}): L0 still OURS {ours}{norm} — You is not restored (the game drives your " +
                       "entity); FOUND a stuck hand-back");
            return;
        }
        if (!restore)
        {
            MpStageLog($"stop verify {name} ({when}): L0 still OURS {ours}{norm} — idle PlayClip just sent (may apply next " +
                       $"update), re-checked in {MpVerifyAfter:0.0} s");
            return;
        }
        string res = MpRestoreIdleClip(d).Replace(" · idle clip ", "idle ");
        MpStageLog($"stop verify {name} ({when}): L0 still OURS {ours}{norm} → {res}");
    }

    // " norm=…" of the L0 src state (two reads 0.3 s apart show whether a stuck clip still ADVANCES). Cold.
    private string MpL0Norm(uint uid)
    {
        var rows = MsReadLayers(uid, out _);
        if (rows != null)
            foreach (var r in rows)
                if (r.Layer == 0) return " norm=" + r.Src.Norm.ToString("0.###", CultureInfo.InvariantCulture);
        return "";
    }

    private string MpOurClipName(long p)
    {
        foreach (var kv in _apClips) if (!kv.Value.FromLoad && (long)kv.Value.Root == p) return kv.Key;
        foreach (var f in _apClipFree) if (!f.Clip.FromLoad && (long)f.Clip.Root == p) return f.Clip.Name + " (freeing)";
        return "?";
    }

    private bool MpOnStageList(MpDancer d)
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (ReferenceEquals(_mpDancers[i], d)) return true;
        return false;
    }

    private string MpVerifyName(MpDancer d)
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (ReferenceEquals(_mpDancers[i], d)) return MpRowName(i);
        return d.Label ?? (d.IsYou ? "You" : "copy");
    }
}
