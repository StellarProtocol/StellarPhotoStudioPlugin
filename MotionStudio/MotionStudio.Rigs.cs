using System;
using System.Collections.Generic;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — PER-DANCER RIGS. Every dancer's clip is converted against THAT dancer's own skeleton (rest pose +
// proportions), not always against yours: a cloned player of another body type, a goblin or a 3 m ogre (local monster
// copy, MotionStudio.Monster.cs) each pose with their own limb lengths and stand at their own hip height
// (Vmd/HipHeight.cs). Before this, every clip was converted once against YOUR rig and played on everyone — same-name
// bones animated, but with your rest pose (ECS-Animation-Rukhanka.md "Local MONSTER copy as a dancer").
//
// Which rig: You and photo copies (CloneModelForPhoto = clones of you) = your rig, with no extra read. A Ghost dancer
// (Clone player copy, mpmon monster) = its own RigDefinitionBlob by ECS uid (ApRigBlobCopyUid, the rigdump route),
// read once per Play all on the main thread (cold). Its hash (first 16 bytes) goes into its cache key (MpClipKey), so:
// dancers sharing a rig share conversions — same (motion, part, rig) → one clip — and a stage of only you + photo copies
// builds exactly the keys it always did (existing cached clips still hit). Falls back to YOUR rig (one log line) when the
// copy isn't loaded yet, its rig can't be read, or the rig has NO bone the dance moves (MpIsMovingBone — such bodies only
// reach the stage via `mpmon … force`). A rig with some moving bones but no full body chain ("Moves partly") converts on
// its own rig in the converter's partial body mode (no hip motion / stand-up; bones move from its own rest pose). A
// foreign-rig conversion that FAILS is retried once on your rig (MpRigRetryOnYours) instead of failing the whole Play all.
//
// Performance: nothing per frame. Rig reads + one GameRig parse per distinct foreign rig at Play all; conversions still
// run one at a time on the worker (MpPumpLoad).
internal sealed partial class MotionStudio
{
    // The FULL body chain (tier A humanoids + tier B beasts/birds have it; fingers, toes, neck, clavicles and arms may be
    // missing — the retarget skips absent bones). Since "Moves partly" (2026-11-30) it is no longer required to dance on the
    // dancer's own rig: it only tells Dances / Beast from Partly (MpMonClassify).
    private static readonly string[] MpBodyChainBones =
    {
        "Hip_J", "Spine1_J", "Head_J", "L_UpLeg_J", "R_UpLeg_J", "L_Leg_J", "R_Leg_J", "L_Foot_J", "R_Foot_J",
    };

    // A retarget bone that visibly MOVES when keyed (MpMonRetargetBones minus Root_J — never keyed — and the toes, which
    // are only aim targets). ≥ 1 of these on a rig = it can dance at least partly (the converter's partial body mode);
    // 0 = Can't dance. Neck_J also counts as Neck1_J (BoneMapping.GameAlias, beast rigs).
    private static bool MpIsMovingBone(string n) => n != "Root_J" && n != "L_Toe_J" && n != "R_Toe_J";

    private readonly Dictionary<string, byte[]> _mpRigBlobs = new(StringComparer.Ordinal);   // rig hash → blob, last Play all

    private static string MpRigShort(string hash) => hash.Length >= 8 ? hash.Substring(0, 8) : hash.Length > 0 ? hash : "-";

    // Play all (MpBeginLoad), after YOUR rig was read into _mpRig/_mpRigHash and before any key is built. Main thread.
    private void MpCollectRigs()
    {
        _mpRigBlobs.Clear();
        _mpPartialRigs.Clear();
        _mpShapeLegRigs.Clear();
        _mpBeastRigs.Clear();
        _mpRigBlobs[_mpRigHash] = _mpRig;
        Dictionary<string, string>? names = null;
        BoneMapping? mapping = null;   // legs by shape: rig-only test, same inputs the converter uses
        HashSet<string>? noBody = null;   // foreign hashes already found without a body chain (logged once each)
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null) continue;
            d.RigHash = _mpRigHash;
            if (i == 0 || d.Ghost == 0 || d.Motion == null) continue;   // You + photo copies = your rig; Stand still needs none
            if (d.Uid == 0) { MpStageLog($"rig: {MpRowName(i)} not loaded yet — dances on your rig (Play all again once it's in)"); continue; }
            byte[]? b = null;
            try { b = ApRigBlobCopyUid(d.Uid); } catch (Exception ex) { MpStageLog($"rig: {MpRowName(i)} read threw {ApMsg(ex)}"); }
            if (b == null || b.Length < 16) { MpStageLog($"rig: {MpRowName(i)} rig not readable — dances on your rig"); continue; }
            var h = Convert.ToHexString(b, 0, 16);
            if (h == _mpRigHash) continue;
            if (!_mpRigBlobs.ContainsKey(h))
            {
                if (noBody != null && noBody.Contains(h)) continue;
                names ??= ApRigNames();
                mapping ??= BoneMapping.LoadEmbedded();
                var miss = MpRigNoMovingBone(b, names, mapping, _mpPartialUp, _mpLegFollow, out var partly, out var standless, out var legs,
                                             out var beast);
                if (miss != null)
                {
                    (noBody ??= new HashSet<string>(StringComparer.Ordinal)).Add(h);
                    MpStageLog($"rig: {MpRowName(i)} rig {MpRigShort(h)} has {miss} — dances on your rig");
                    continue;
                }
                if (partly.Length > 0)
                    MpStageLog($"rig: {MpRowName(i)} rig {MpRigShort(h)} has no full body chain — moves partly on its own rig: {partly}");
                if (standless) _mpPartialRigs.Add(h);   // converts in partial mode → its key carries the mppartial modes
                if (legs > 0) _mpShapeLegRigs.Add(h);   // … and the mplegs mode
                if (beast != null)   // its key carries the mpbeast mode (MotionStudio.Beast.cs)
                {
                    _mpBeastRigs.Add(h);
                    MpStageLog($"rig: {MpRowName(i)} rig {MpRigShort(h)} is a beast (Hip_J→Head_J " +
                               $"{beast.SpineDeg.ToString("0", System.Globalization.CultureInfo.InvariantCulture)}° off up) — mpbeast {MpBeastMode}");
                }
                _mpRigBlobs[h] = b;
            }
            d.RigHash = h;
        }
        MpStageLog("rigs: " + MpRigSummary());
    }

    // null = the rig has ≥ 1 moving retarget bone or leg found by shape (it converts on its own rig); else why not ("no bone
    // the dance moves" / "a rig that didn't parse: …"). partly = "" for a full body chain, else what moves (one log line).
    // standless = the converter's own partial-body test (VmdConverter: !CanStandUp(Hip_J)) — not the
    // same as "no full body chain" (MpBodyChainBones). legs = legs found by shape (0 with `mplegs follow off`). beast =
    // BeastPose.Detect (full body chain, horizontal spine) or null. Cold.
    private static string? MpRigNoMovingBone(byte[] blob, Dictionary<string, string> names, BoneMapping mapping, PartialUp up,
                                             LegFollow follow, out string partly, out bool standless, out int legs,
                                             out BeastInfo? beast)
    {
        partly = "";
        standless = false;
        legs = 0;
        beast = null;
        GameRig rig;
        try { rig = GameRig.FromBlob(blob, names); }
        catch (Exception ex) { return "a rig that didn't parse: " + ex.Message; }
        standless = !rig.CanStandUp("Hip_J");   // mapping_default.json hip.game
        if (!standless) beast = BeastPose.Detect(rig, "Hip_J");   // same test the converter runs (VmdConverter)
        bool full = true;
        foreach (var n in MpBodyChainBones) if (rig.Find(n) < 0) { full = false; break; }
        var sb = new StringBuilder();
        foreach (var n in MpMonRetargetBones)
            if (MpIsMovingBone(n) && BoneMapping.FindGame(rig, n) >= 0) sb.Append(sb.Length > 0 ? " " : "").Append(n);
        if (follow != LegFollow.Off) legs = MpShapeLegCount(rig, mapping, up);
        if (legs > 0) sb.Append(sb.Length > 0 ? " + " : "").Append("legs by shape (").Append(legs).Append(')');
        if (sb.Length == 0) return "no bone the dance moves";
        if (!full) partly = sb.ToString();
        return null;
    }

    // Legs found by SHAPE on a partial rig without named leg chains (Vmd/ShapeLegs.cs) — the same rig-only test, frame
    // (Retargeter.PartialFrame under the `mppartial up` rule) and mapping the converter uses, so both agree. 0 otherwise. Cold.
    private static int MpShapeLegCount(GameRig rig, BoneMapping mapping, PartialUp up)
    {
        if (rig.CanStandUp("Hip_J") || rig.HasLegChains()) return 0;
        Retargeter.PartialFrame(rig, up, out var f, out _);
        return ShapeLegs.Find(rig, mapping, f, out _, out _).Count;
    }

    // "2 distinct — 1A2B3C4D (yours): You, Copy 1 · 5E6F7A8B: Monster 80046" (dancers with a motion only). Cold.
    private string MpRigSummary()
    {
        var order = new List<string> { _mpRigHash };
        foreach (var h in _mpRigBlobs.Keys) if (h != _mpRigHash) order.Add(h);
        var sb = new StringBuilder();
        sb.Append(order.Count).Append(" distinct");
        foreach (var h in order)
        {
            sb.Append(h == order[0] ? " — " : " · ").Append(MpRigShort(h)).Append(h == _mpRigHash ? " (yours):" : ":");
            int n = 0;
            for (int i = 0; i <= _mpCopyCount; i++)
                if (_mpDancers[i] is { Motion: not null } d && d.RigHash == h) sb.Append(n++ == 0 ? " " : ", ").Append(MpRowName(i));
            if (n == 0) sb.Append(" -");
        }
        return sb.ToString();
    }

    // The conversion job's rig for a need (+ hip reference / camera scale when it isn't yours).
    private byte[] MpRigFor(MpNeed n, ApVmdJob job)
    {
        byte[]? b = null;
        bool yours = n.RigHash == _mpRigHash || !_mpRigBlobs.TryGetValue(n.RigHash, out b);
        job.HipRefRig = yours ? null : _mpRig;   // HipHeight.cs: scale the hip from yours
        job.CamScale = yours;                    // the MMD camera follows YOUR hip scale only
        return yours || b == null ? _mpRig : b;
    }

    // A conversion on a foreign rig failed: re-key the need to YOUR rig (the pre-per-rig behaviour) and let the pump run it
    // (it may even be cached already). true = retried; false = it was your rig → the caller fails the Play all.
    private bool MpRigRetryOnYours(MpNeed n)
    {
        if (n.RigHash == _mpRigHash) return false;
        MpStageLog($"rig: {n.File.Name} on rig {MpRigShort(n.RigHash)} failed — converting it on your rig instead");
        n.RigHash = _mpRigHash;
        n.Key = MpClipKey(n.File, n.Start, n.End, _mpRigHash, n.Skirt, out var tpose);
        n.Tpose = tpose;
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { } d && d.Need == n) d.RigHash = _mpRigHash;
        return true;
    }
}
