using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — `mpmon` probe, read side (job + command = MotionStudio.Monster.cs): which monster you target, and
// does its rig carry the humanoid body chain the VMD retarget needs (its clips are converted on its OWN rig — Plugin.
// MotionPlayer.Rigs.cs)? All cold (one command, or once when the probe model is ready).
//
// Target (Target-Tracking.md): your entity's GetAttr<long>(AttrTargetId = 30), else AttrTargetUuid = 450, else the hard
// lock ZWorld.LockTargetUuid → ZEntityMgr.GetEntity(uuid). "Is a monster" = uuid entType bits ((uuid >> 6) & 31) == 1
// (EntMonster; never test uuid & 0xFFFF — bits 14/15 can be set). Model id = ZEntity.ModelId, config id = ZEntity.BaseId.
//
// Rig: the FULL bone list comes from the model's RigDefinitionBlob (the `rigdump` route, ApRigBlobCopyUid — names from
// the ~870-name hash table ApRigNames, unknown hashes print as #<8 hex>), plus HasTransform(uid, name) hit/miss for every
// bone the retarget maps (tools\vmd2clip\mapping_default.json "bones" keys + Root_J + toes).
internal sealed partial class MotionStudio
{
    // Every game bone the VMD retarget keys (mapping_default.json) + Root_J and the toe aim bones.
    private static readonly string[] MpMonRetargetBones =
    {
        "Root_J", "Hip_J", "Spine1_J", "Spine2_J", "Neck_J", "Head_J",
        "L_Clavicle_J", "R_Clavicle_J", "L_Arm_J", "R_Arm_J", "L_ForeArm_J", "R_ForeArm_J",
        "L_Wrist_J", "R_Wrist_J", "L_Hand_J", "R_Hand_J",
        "L_UpLeg_J", "R_UpLeg_J", "L_Leg_J", "R_Leg_J", "L_Foot_J", "R_Foot_J", "L_Toe_J", "R_Toe_J",
        "L_Thumb1_J", "L_Thumb2_J", "L_Thumb3_J", "R_Thumb1_J", "R_Thumb2_J", "R_Thumb3_J",
        "L_Index1_J", "L_Index2_J", "L_Index3_J", "R_Index1_J", "R_Index2_J", "R_Index3_J",
        "L_Middle1_J", "L_Middle2_J", "L_Middle3_J", "R_Middle1_J", "R_Middle2_J", "R_Middle3_J",
        "L_Ring1_J", "L_Ring2_J", "L_Ring3_J", "R_Ring1_J", "R_Ring2_J", "R_Ring3_J",
        "L_Pinky1_J", "L_Pinky2_J", "L_Pinky3_J", "R_Pinky1_J", "R_Pinky2_J", "R_Pinky3_J",
    };

    // The full body = MpBodyChainBones (MotionStudio.Rigs.cs): Hip/Spine1/Head + both UpLeg/Leg/Foot. Tier A humanoids
    // and tier B beasts have it; a rig with only some moving bones (MpIsMovingBone) still dances "partly" on its own rig.

    private sealed class MpMonRig
    {
        public bool Hip, Core, Same, Read;
        public string Missing = "", Hash = "", YourHash = "";
        public string Moves = "";   // no body chain: the moving bones it has ("" = none → can't dance)
    }

    // ── target → entity ───────────────────────────────────────────────────────────────────────────────────────────

    // ── rig report (once, when the probe model is ready) ──────────────────────────────────────────────────────────
    private MpMonRig MpMonRigReport(uint uid)
    {
        var r = new MpMonRig();
        var inv = CultureInfo.InvariantCulture;

        // 1. HasTransform per retarget bone — authoritative for this uid (the same test MpTargetReady uses for Hip_J).
        var hit = new StringBuilder();
        var miss = new StringBuilder();
        var missCore = new StringBuilder();
        foreach (var n in MpMonRetargetBones)
        {
            bool has = ApHasTransform(uid, n) == true;
            (has ? hit : miss).Append(' ').Append(n);
        }
        foreach (var n in MpBodyChainBones)
            if (ApHasTransform(uid, n) != true) missCore.Append(' ').Append(n);
        r.Hip = ApHasTransform(uid, "Hip_J") == true;
        r.Core = missCore.Length == 0;
        r.Missing = missCore.ToString().Trim();
        r.Moves = r.Core ? "" : MpMonMovingBones(uid);
        MpMonLog($"retarget bones HIT ({MpMonCount(hit)}/{MpMonRetargetBones.Length}):{hit}");
        MpMonLog($"retarget bones MISS ({MpMonCount(miss)}):{(miss.Length == 0 ? " none" : miss.ToString())}");

        // 2. The full rig from its RigDefinitionBlob (+ yours for the hash / overlap).
        byte[]? b;
        try { b = ApRigBlobCopyUid(uid); } catch (Exception ex) { MpMonLog($"rig blob read failed {ApMsg(ex)}"); b = null; }
        if (b == null || b.Length < 0x28 || !ApBArr(b, 0x10, ApRigBoneSz, out var bs, out var bn))
        { MpMonLog("rig blob unreadable — full bone list skipped"); return r; }
        r.Read = true;
        r.Hash = ApHex(b, 0, 16);
        var names = ApRigNames();
        var yours = new HashSet<string>(StringComparer.Ordinal);
        byte[]? y = null;
        try { y = ApRigBlobCopy(clone: false, out _); } catch (Exception ex) { MpMonLog($"your rig read failed {ApMsg(ex)}"); }
        if (y != null && y.Length >= 0x28 && ApBArr(y, 0x10, ApRigBoneSz, out var ys, out var yn))
        {
            r.YourHash = ApHex(y, 0, 16);
            for (int i = 0; i < yn; i++) yours.Add(ApHex(y, ys + i * ApRigBoneSz, 16));
        }
        r.Same = r.YourHash.Length > 0 && r.Hash == r.YourHash;
        int shared = 0, named = 0;
        var line = new StringBuilder();
        MpMonLog($"rig hash {r.Hash} bones={bn} root={BitConverter.ToInt32(b, 0x24).ToString(inv)} | your rig {(r.YourHash.Length > 0 ? r.YourHash : "unreadable")} " +
                 $"bones={yours.Count} → {(r.Same ? "SAME rig" : "DIFFERENT rig")}");
        for (int i = 0; i < bn; i++)
        {
            int o = bs + i * ApRigBoneSz;
            var hex = ApHex(b, o, 16);
            if (yours.Contains(hex)) shared++;
            bool has = names.TryGetValue(hex, out var nm);
            if (has) named++;
            line.Append(i.ToString(inv)).Append(':').Append(has ? nm : "#" + hex.Substring(0, 8))
                .Append('<').Append(BitConverter.ToInt32(b, o + 0x10).ToString(inv)).Append("  ");
            if ((i + 1) % 6 == 0 || i == bn - 1) { MpMonLog("  " + line); line.Clear(); }
        }
        MpMonLog($"rig bones: {bn} ({named} named, {bn - named} unknown hash), {shared} shared with your rig (by name hash) " +
                 "— format index:name<parent");
        return r;
    }

    // What a body turned out to be (Add monster tag, remembered per ModelID — .MonsterList.cs). Cold: once per add.
    //   Dances = the body chain + both arms/hands + every finger bone the retarget keys (a full humanoid)
    //   Beast  = the body chain, but no arms/hands/fingers (four legs: it stands up to dance, so it poses oddly)
    //   Partly = ≥ 1 moving retarget bone (MpIsMovingBone: Root_J / toes don't count) but no body chain — those bones
    //            move from its own rest pose, no hip motion (converter partial body). `moves` lists them.
    //            A body with NO moving retarget bone but legs found by SHAPE (Vmd/ShapeLegs.cs: unnamed leg chains)
    //            counts as Partly too (`moves` = "legs by shape (N)") — read from its rig blob, only in that case.
    //   Cant   = not one moving bone (non-ECS models are tagged Cant earlier, MpMonClassic)
    // `missing` = the body-chain bones it lacks ("" for Dances / Beast).
    private static readonly string[] MpMonArmBones =
        { "L_Arm_J", "R_Arm_J", "L_ForeArm_J", "R_ForeArm_J", "L_Hand_J", "R_Hand_J" };

    private MpmTag MpMonClassify(uint uid, out string missing, out string moves)
    {
        var miss = new StringBuilder();
        foreach (var n in MpBodyChainBones)
            if (ApHasTransform(uid, n) != true) miss.Append(' ').Append(n);
        missing = miss.ToString().Trim();
        moves = "";
        if (missing.Length > 0)
        {
            moves = MpMonMovingBones(uid);
            if (moves.Length == 0 && MpMonShapeLegs(uid) is var legs && legs > 0) moves = $"legs by shape ({legs})";
            return moves.Length > 0 ? MpmTag.Partly : MpmTag.Cant;
        }
        foreach (var n in MpMonArmBones)
            if (ApHasTransform(uid, n) != true) return MpmTag.Beast;
        foreach (var n in MpMonRetargetBones)   // the finger bones (Thumb / Index / Middle / Ring / Pinky 1-3, both hands)
            if ((n.Contains("Thumb") || n.Contains("Index") || n.Contains("Middle") || n.Contains("Ring") || n.Contains("Pinky")) &&
                ApHasTransform(uid, n) != true) return MpmTag.Beast;
        return MpmTag.Dances;
    }

    // Legs found by shape on this uid's rig (MpShapeLegCount, MotionStudio.Rigs.cs) — a fact about the body, so the
    // `mplegs follow` mode doesn't matter here. 0 = none / rig unreadable. Cold: once per Add, only for a body with no
    // moving retarget bone.
    private int MpMonShapeLegs(uint uid)
    {
        try
        {
            if (ApRigBlobCopyUid(uid) is not { Length: >= 0x28 } b) return 0;
            return MpShapeLegCount(GameRig.FromBlob(b, ApRigNames()), BoneMapping.LoadEmbedded(), _mpPartialUp);
        }
        catch (Exception ex) { MpMonLog($"legs by shape: rig read failed {ApMsg(ex)}"); return 0; }
    }

    // "Head_J L_Arm_J …" — the moving retarget bones this uid has (Neck1_J answers for Neck_J, as in the converter). Cold.
    private static string MpMonMovingBones(uint uid)
    {
        var sb = new StringBuilder();
        foreach (var n in MpMonRetargetBones)
            if (MpIsMovingBone(n) && (ApHasTransform(uid, n) == true || (n == "Neck_J" && ApHasTransform(uid, "Neck1_J") == true)))
                sb.Append(sb.Length > 0 ? " " : "").Append(n);
        return sb.ToString();
    }

    private static int MpMonCount(StringBuilder sb)
    {
        int n = 0;
        for (int i = 0; i < sb.Length; i++) if (sb[i] == ' ') n++;
        return n;
    }

    private void MpMonLog(string s) => ApLine("[MpMon] " + s);   // out.txt + BepInEx log (cold paths only)
}
