using System;
using System.Collections.Generic;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — `bones`: discover the ECS rig's bone names. No managed API exposes the rig's name list (bones are keyed by
// Hash128 in RigBoneInfo; ECSZModelGameObject keeps no name list; SetMesh's bonesName is only passed through), so we
// probe ECSModelResourceManager.HasTransform(uid, name) over a candidate set. Seeds: the `_J` scheme the game's own
// literals use (Root_J, Hip_J, L_Clavicle_J, L_Hand_J, R_Middle2_J, EFF_HEAD_J, cfg_ep_sd_*_j_point; head_j/spine2_j in
// Lua), Unity-Humanoid names, and Bip001 names. Each base name is tried as written plus lower/UPPER/Title-per-segment.
internal sealed partial class MotionStudio
{
    private static readonly string[] ApCenterBones =
    {
        "Root", "Hip", "Hips", "Pelvis", "Waist", "Spine", "Spine0", "Spine1", "Spine2", "Spine3", "Chest", "UpperChest",
        "Neck", "Neck1", "Head", "HeadTop", "Head_End", "Eye", "Jaw", "Center", "Groove", "Body",
    };

    private static readonly string[] ApSideBones =
    {
        "Shoulder", "Clavicle", "Arm", "UpArm", "UpperArm", "ArmTwist", "Elbow", "ForeArm", "LowerArm", "ForeArmTwist",
        "Wrist", "Hand", "HandTwist", "Grip", "UpLeg", "UpperLeg", "Thigh", "Leg", "LowerLeg", "Knee", "Calf", "Foot",
        "Ankle", "Toe", "Toe0", "Toes", "ToeBase", "Eye", "Breast",
        "Thumb0", "Thumb1", "Thumb2", "Thumb3", "Index1", "Index2", "Index3", "Middle1", "Middle2", "Middle3",
        "Ring1", "Ring2", "Ring3", "Pinky1", "Pinky2", "Pinky3", "Little1", "Little2", "Little3",
    };

    private static readonly string[] ApHumanoidBones =
    {
        "Hips", "Spine", "Chest", "UpperChest", "Neck", "Head", "Jaw", "LeftEye", "RightEye",
        "LeftShoulder", "LeftUpperArm", "LeftLowerArm", "LeftHand", "RightShoulder", "RightUpperArm", "RightLowerArm", "RightHand",
        "LeftUpperLeg", "LeftLowerLeg", "LeftFoot", "LeftToes", "RightUpperLeg", "RightLowerLeg", "RightFoot", "RightToes",
    };

    private static readonly string[] ApBipBones =
    {
        "Bip001", "Bip001 Pelvis", "Bip001 Spine", "Bip001 Spine1", "Bip001 Spine2", "Bip001 Neck", "Bip001 Head",
        "Bip001 L Clavicle", "Bip001 L UpperArm", "Bip001 L Forearm", "Bip001 L Hand", "Bip001 L Thigh", "Bip001 L Calf",
        "Bip001 L Foot", "Bip001 L Toe0", "Bip001 R Clavicle", "Bip001 R UpperArm", "Bip001 R Forearm", "Bip001 R Hand",
        "Bip001 R Thigh", "Bip001 R Calf", "Bip001 R Foot", "Bip001 R Toe0",
    };

    // Literal names the game itself uses (stringliteral.json / Lua).
    private static readonly string[] ApLiteralBones =
    {
        "Root_J", "ROOT_J", "Hip_J", "L_Clavicle_J", "R_Clavicle_J", "L_Hand_J", "R_Hand_J", "L_Grip_J", "R_Grip_J",
        "L_Middle2_J", "R_Middle2_J", "EFF_HEAD_J", "EFF_HIP_J", "EFF_SPINE2_J", "head_j", "spine2_j",
        "cfg_ep_sd_head_j_point", "cfg_ep_sd_hip_j_point", "cfg_ep_sd_spine2_j_point", "cfg_ep_sd_l_arm_j_point",
        "cfg_ep_sd_r_arm_j_point", "cfg_ep_sd_l_forearm_j_point", "cfg_ep_sd_r_forearm_j_point",
        "cfg_ep_sd_l_upleg_j_point", "cfg_ep_sd_r_upleg_j_point", "cfg_ep_sd_l_leg_j_point", "cfg_ep_sd_r_leg_j_point",
        "root", "Root", "Head", "Bip001",
    };

    private static List<string> ApBoneCandidates(IEnumerable<string> extras)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        void Add(string s) { if (s.Length > 0 && seen.Add(s)) list.Add(s); }
        void AddVariants(string s) { Add(s); Add(s.ToLowerInvariant()); Add(s.ToUpperInvariant()); Add(ApTitleSegments(s)); }

        foreach (var s in extras) Add(s);   // extras first, exactly as typed
        foreach (var s in ApLiteralBones) Add(s);
        foreach (var b in ApCenterBones) { AddVariants(b + "_J"); AddVariants(b); }
        foreach (var b in ApSideBones)
            foreach (var side in new[] { "L_", "R_" })
            { AddVariants(side + b + "_J"); AddVariants(side + b); }
        foreach (var s in ApHumanoidBones) Add(s);
        foreach (var s in ApBipBones) Add(s);
        return list;
    }

    // "L_UPLEG_J" / "l_upleg_j" → "L_Upleg_J" (each '_' segment: first char upper, rest lower).
    private static string ApTitleSegments(string s)
    {
        var parts = s.Split('_');
        for (int i = 0; i < parts.Length; i++)
            if (parts[i].Length > 0)
                parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i].Substring(1).ToLowerInvariant();
        return string.Join("_", parts);
    }

    // ── bonehash <name> ───────────────────────────────────────────────────────────────────────────────────────────

    // ── bonereadunsafe [clone] <name> ─────────────────────────────────────────────────────────────────────────────
}
