using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — rig blob parse + rig.json/rig.bin writer (managed copy only, every read bounds-checked). Layout
// (ECS-Animation-Rukhanka.md "Rig blob", dump.cs 1422835–1422902):
//   RigDefinitionBlob: Hash128 hash@0 · BlobArray<RigBoneInfo> bones@0x10 · BlobPtr<HumanData> humanData@0x18
//     · BlobPtr aimIK@0x1C · BlobPtr twoBoneIK@0x20 · int rootBoneIndex@0x24.
//   RigBoneInfo 0x88: hash@0 · int parentBoneIndex@0x10 · BoneTransform refPose@0x14 {float3 pos@+0, quaternion rot@+0xC
//     (x,y,z,w), float3 scale@+0x1C, float4x4@+0x28} · int humanBodyPart@0x7C · BlobArray<int> childIndex@0x80.
//   HumanData: BlobArray<HumanRotationData> humanRotData@0 (indexed by SKELETON bone) · BlobArray<int> humanBoneToSkeleton@8.
//   HumanRotationData 0x44: float3 min@0 · float3 max@0xC · quat preRot@0x18 · quat postRot@0x28 · float3 sign@0x38.
//   BlobPtr = {int offset relative to the field}; offset 0 = null (Unity's IsValid convention).
internal sealed partial class MotionStudio
{
    private const int ApRigBoneSz = 0x88;
    private Dictionary<string, string>? _apRigNames;   // hash hex (memory order) → name, known + `bones` candidates

    // The 69 in-game names plus every `bones` candidate (~800, one CalculateHash128 each, cold, cached after first use).
    private Dictionary<string, string> ApRigNames()
    {
        if (_apRigNames != null) return _apRigNames;
        var d = new Dictionary<string, string>(ApKnownHashes(), StringComparer.Ordinal);
        var buf = new byte[16];
        foreach (var n in ApBoneCandidates(Array.Empty<string>()))
        {
            try { if (ApBoneHash(n) is { } h && ApHashBytes(h, buf)) d.TryAdd(ApHex(buf, 0, 16), n); }
            catch { }
        }
        ApLine($"name table: {d.Count} hashed names");
        if (d.Count > 0) _apRigNames = d;
        return d;
    }
}
