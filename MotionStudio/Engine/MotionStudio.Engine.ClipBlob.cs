using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — clip blob reading + the modified copy (`clipdump` / `clipmod` / `clipmodall`). Layouts (dump.cs):
//   BlobAssetHeader (1087935, 32 B, sits right BEFORE the root): void* ValidationPtr@0 · int Length@8 · Allocator@0xC
//     · ulong Hash@0x10. A real BlobAssetReference has ValidationPtr == root — that, plus a sane Length, is the gate
//     before we read ANYTHING else (a wrong Length would make the copy read unmapped memory = uncatchable crash).
//   AnimationClipBlob (1422390, 0x48): Hash128 hash@0 · BlobArray bones@0x10 (BoneClipBlob) · seedTable@0x18 (int2)
//     · curves@0x20 · ikCurves@0x28 (BoneClipBlob) · events@0x30 (0x14 each) · uint flags@0x38 · cycleOffset@0x3C
//     · length@0x40 · additiveReferencePoseTime@0x44.
//   BlobArray<T> (1088693) {int m_OffsetPtr; int m_Length}: offset is relative to the m_OffsetPtr field itself (blobs
//     are position-independent, so a byte copy stays valid).
//   BoneClipBlob 0x1C: Hash128 hash@0 · bool isHumanMuscleClip@0x10 · BlobArray<AnimationCurve>@0x14.
//   AnimationCurve 0xC: short binding@0 (0 T,1 Q,2 Euler,3 Muscle,4 Scale,5 ?) · short channel@2 · BlobArray<KeyFrame>@4.
//   KeyFrame 0x10: float v, inTan, outTan, time.
// After the header gate the whole blob (Length bytes) is copied ONCE into a managed byte[] and parsed there, so every
// later read is a bounds-checked array index, never a raw pointer deref.
internal sealed partial class MotionStudio
{
    // The 69 names HasTransform found in-game (ECS-Animation-Rukhanka.md "In-game probe results").
    private static IEnumerable<string> ApKnownBoneNames()
    {
        foreach (var c in new[] { "Root", "Hip", "Spine1", "Spine2", "Spine3", "Chest", "Neck", "Head" }) yield return c + "_J";
        foreach (var s in new[] { "L_", "R_" })
        {
            foreach (var b in new[] { "Clavicle", "Arm", "ForeArm", "Wrist", "Hand", "Grip", "UpLeg", "Leg", "Foot", "Toe" })
                yield return s + b + "_J";
            foreach (var f in new[] { "Thumb", "Index", "Middle", "Ring", "Pinky" })
                for (int n = 1; n <= 3; n++) yield return s + f + n + "_J";
        }
        foreach (var p in new[] { "head", "hip", "spine2", "l_arm", "r_arm", "l_forearm", "r_forearm", "l_upleg", "r_upleg", "l_leg", "r_leg" })
            yield return "cfg_ep_sd_" + p + "_j_point";
    }

    private Dictionary<string, string>? _apKnownHashes;   // hash hex (memory byte order) → bone name

    private Dictionary<string, string> ApKnownHashes()
    {
        if (_apKnownHashes != null) return _apKnownHashes;
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        var buf = new byte[16];
        int fail = 0;
        foreach (var n in ApKnownBoneNames())
        {
            try { if (ApBoneHash(n) is { } h && ApHashBytes(h, buf)) d[ApHex(buf, 0, 16)] = n; else fail++; }
            catch { fail++; }
        }
        ApLine($"known-name hashes: {d.Count} computed, {fail} failed (hex = Hash128 bytes in memory order)");
        if (d.Count > 0) _apKnownHashes = d;   // don't pin a failed attempt
        return d;
    }

    // The boxed Il2CppInterop Hash128 is a blittable explicit-layout struct (uint4 Value) → pin and copy its 16 bytes.
    private static bool ApHashBytes(object boxed, byte[] dst)
    {
        try
        {
            if (Marshal.SizeOf(boxed.GetType()) != 16) return false;
            var h = GCHandle.Alloc(boxed, GCHandleType.Pinned);
            try { Marshal.Copy(h.AddrOfPinnedObject(), dst, 0, 16); }
            finally { h.Free(); }
            return true;
        }
        catch { return false; }
    }

    private static string ApHex(byte[] b, int off, int n)
    {
        var sb = new StringBuilder(n * 2);
        for (int i = 0; i < n; i++) sb.Append(b[off + i].ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    // BlobArray at `field` → [start, start + count*elem) inside b. False = out of bounds (caller aborts).
    private static bool ApBArr(byte[] b, int field, int elem, out int start, out int count)
    {
        start = 0; count = 0;
        if (field < 0 || field + 8 > b.Length) return false;
        int off = BitConverter.ToInt32(b, field);
        count = BitConverter.ToInt32(b, field + 4);
        if (count < 0) return false;
        if (count == 0) return true;
        long s = (long)field + off, e = s + (long)count * elem;
        if (s < 0 || e > b.Length) return false;
        start = (int)s;
        return true;
    }

    // ── header gate + copy ────────────────────────────────────────────────────────────────────────────────────────
    private unsafe bool ApClipHeader(ApClip c, bool force)
    {
        if (c.Length > 0) return true;   // checked before (custom clips are created with it)
        long root = (long)c.Root;
        if (root == 0 || (root & 7) != 0) { ApLine($"root 0x{root:X} null/misaligned — abort"); return false; }
        ApLine($"reading BlobAssetHeader at 0x{root - 32:X} (32 bytes before root)");
        byte* h = (byte*)(root - 32);
        long valid = (long)*(IntPtr*)h;
        int len = *(int*)(h + 8), alloc = *(int*)(h + 0xC);
        ulong hash = *(ulong*)(h + 0x10);
        ApLine($"header: ValidationPtr=0x{valid:X} ({(valid == root ? "== root" : "!= root")}) Length={len} Allocator=0x{alloc:X} Hash=0x{hash:X16}");
        if (len <= 0x48 || len >= 64 * 1024 * 1024) { ApLine("Length out of range (0x48 .. 64 MB) — abort"); return false; }
        if (valid != root)
        {
            if (!force) { ApLine("ValidationPtr != root → not a plain BlobAssetReference layout; abort (add `force` to trust Length)"); return false; }
            ApLine("force: trusting Length anyway");
        }
        c.Length = len;
        c.HeaderHash = hash;
        return true;
    }

    private byte[]? ApClipBytes(string name, bool force)
    {
        if (!_apClips.TryGetValue(name, out var c)) { ApLine($"no clip '{name}' held — clipload first"); return null; }
        if (!ApClipHeader(c, force)) return null;
        ApLine($"copying {c.Length} bytes from 0x{(long)c.Root:X}");
        var b = new byte[c.Length];
        Marshal.Copy(c.Root, b, 0, c.Length);
        return b;
    }

    // ── clipdump <name> [maxBones] [force] ────────────────────────────────────────────────────────────────────────

    // ── clipmod <src> <bone> x y z [raw] [newhash] [force]  ·  clipmodall <src> x y z [...] ─────────────────────────

    // Default: Unity's own BlobAssetReference<AnimationClipBlob>.Create(void*, int) — copies the bytes behind a fresh
    // header (ValidationPtr/Length/Hash written by Unity). Needs that generic instantiation to be callable natively.
    // Also the `clipfile` path (any name → several custom clips can be held at once).
    private unsafe ApClip? ApClipCreateRef(byte[] b, string name, string source)
    {
        var api = ApClipApiGet();
        if (api == null) return null;
        var open = StellarInterop.FindType("Unity.Entities.BlobAssetReference`1");
        if (open == null) { ApLine("BlobAssetReference`1 not found — retry with `raw`"); return null; }
        Type bar;
        try { bar = open.MakeGenericType(api.Ebp.GetGenericArguments()[0]); }
        catch (Exception ex) { ApLine($"BlobAssetReference<AnimationClipBlob> not constructible ({ApMsg(ex)}) — retry with `raw`"); return null; }
        var create = bar.GetMethod("Create", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(void*), typeof(int) }, null);
        var getPtr = bar.GetMethod("GetUnsafePtr", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (create == null || getPtr == null) { ApLine($"Create(void*,int)={create != null} GetUnsafePtr={getPtr != null} — retry with `raw`"); return null; }

        ApLine($"about to call BlobAssetReference<AnimationClipBlob>.Create(ptr, {b.Length})");
        object? r;
        fixed (byte* p = b) r = create.Invoke(null, new object[] { Pointer.Box(p, typeof(void*)), b.Length });
        if (r == null) { ApLine("Create returned null"); return null; }
        var root = getPtr.Invoke(r, null) is { } boxed ? (IntPtr)Pointer.Unbox(boxed) : IntPtr.Zero;
        if (root == IntPtr.Zero) { ApLine("GetUnsafePtr = null"); return null; }
        var ebp = ApMakeEbp(root);
        if (ebp == null) { try { ApCall(r, "Dispose"); } catch { } return null; }
        return new ApClip { Name = name, Ptr = ebp, Root = root, Length = b.Length, BlobRef = r, Source = source };
    }

    // A fresh ExternalBlobPtr<AnimationClipBlob> (parameterless ctor = il2cpp_object_new, zeroed) with ptr = root.
    private unsafe object? ApMakeEbp(IntPtr root)
    {
        var api = ApClipApiGet();
        if (api == null) return null;
        try
        {
            var o = Activator.CreateInstance(api.Ebp)!;
            api.PtrProp.SetValue(o, Pointer.Box((void*)root, typeof(void*)));
            var back = ApPtrOf(o);
            if (back != root) { ApLine($"ExternalBlobPtr.ptr readback 0x{(long)back:X} != 0x{(long)root:X} — abort"); return null; }
            return o;
        }
        catch (Exception ex) { ApLine($"ExternalBlobPtr build failed {ApMsg(ex)}"); return null; }
    }
}
