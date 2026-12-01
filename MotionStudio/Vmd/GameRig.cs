using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Stellar.PhotoStudio.Vmd;

// Game rig (RigDefinitionBlob) — port of tools\vmd2clip\rig.py: load from the RAW blob bytes (in-game: copied by the
// rigdump route on the main thread) or from the probe's rig.json (offline parity test), parents-first order, rest FK,
// and the standing-hip rest override. refPose = LOCAL transform relative to the parent (Unity left-handed, Y-up, metres,
// character faces +Z). Blob layout (ECS-Animation-Rukhanka.md "Rig blob"): bones BlobArray@0x10, rootBoneIndex@0x24;
// RigBoneInfo 0x88 = hash@0, parent@0x10, refPose pos@0x14 / rot@0x20 / scale@0x30.
internal sealed class RigBone
{
    public int Index, Parent;
    public string? Name;
    public byte[] Hash = new byte[16];
    public V3 Pos, Scale;
    public Q4 Rot;
}

internal sealed class GameRig
{
    public RigBone[] Bones = Array.Empty<RigBone>();
    public byte[] RigHash = new byte[16];   // RigDefinitionBlob.hash (first 16 bytes); zeros for a rig.json
    public int RootIndex;
    public int[] Order = Array.Empty<int>();
    public List<int>[] Children = Array.Empty<List<int>>();
    public V3[] RestWPos = Array.Empty<V3>(), RestWScale = Array.Empty<V3>();
    public Q4[] RestWRot = Array.Empty<Q4>();
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (V3 Pos, Q4 Rot)> _restOverride = new();

    public int Find(string name) => _byName.TryGetValue(name, out var i) ? i : -1;

    /// <summary>Raw RigDefinitionBlob root bytes; names = hash hex (memory order, lower case) → bone name.</summary>
    public static GameRig FromBlob(byte[] b, IReadOnlyDictionary<string, string> names)
    {
        if (b.Length < 0x28 || !BlobUtil.Arr(b, 0x10, 0x88, out var bs, out var bn))
            throw new InvalidDataException("rig blob: bones BlobArray out of bounds");
        var bones = new RigBone[bn];
        for (int i = 0; i < bn; i++)
        {
            int o = bs + i * 0x88;
            var rb = new RigBone
            {
                Index = i, Parent = BitConverter.ToInt32(b, o + 0x10),
                Pos = BlobUtil.V3At(b, o + 0x14), Rot = BlobUtil.Q4At(b, o + 0x20).Norm(), Scale = BlobUtil.V3At(b, o + 0x30),
            };
            Buffer.BlockCopy(b, o, rb.Hash, 0, 16);
            rb.Name = names.TryGetValue(Convert.ToHexString(rb.Hash).ToLowerInvariant(), out var nm) ? nm : null;
            bones[i] = rb;
        }
        var g = Build(bones, BitConverter.ToInt32(b, 0x24));
        Buffer.BlockCopy(b, 0, g.RigHash, 0, 16);
        return g;
    }

    /// <summary>The probe's rig.json (Engine/MotionStudio.Engine.RigJson.cs).</summary>
    public static GameRig FromJson(byte[] utf8)
    {
        using var doc = JsonDocument.Parse(utf8);
        var root = doc.RootElement;
        var list = new List<RigBone>();
        foreach (var e in root.GetProperty("bones").EnumerateArray())
        {
            var hex = e.GetProperty("hash").GetString() ?? "";
            if (hex.Length != 32) throw new InvalidDataException($"bone {list.Count}: hash must be 32 hex chars");
            var p = e.GetProperty("pos"); var r = e.GetProperty("rot");
            var rb = new RigBone
            {
                Index = list.Count, Parent = e.GetProperty("parent").GetInt32(),
                Name = e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
                Hash = Convert.FromHexString(hex),
                Pos = new V3(p[0].GetDouble(), p[1].GetDouble(), p[2].GetDouble()),
                Rot = new Q4(r[0].GetDouble(), r[1].GetDouble(), r[2].GetDouble(), r[3].GetDouble()).Norm(),
                Scale = e.TryGetProperty("scale", out var s) ? new V3(s[0].GetDouble(), s[1].GetDouble(), s[2].GetDouble()) : new V3(1, 1, 1),
            };
            list.Add(rb);
        }
        var g = Build(list.ToArray(), root.TryGetProperty("rootBoneIndex", out var ri) ? ri.GetInt32() : 0);
        if (root.TryGetProperty("rigHash", out var rh) && rh.GetString() is { Length: 32 } hx) g.RigHash = Convert.FromHexString(hx);
        return g;
    }

    private static GameRig Build(RigBone[] bones, int root)
    {
        var g = new GameRig { Bones = bones, RootIndex = root, Children = new List<int>[bones.Length] };
        for (int i = 0; i < bones.Length; i++) g.Children[i] = new List<int>();
        foreach (var b in bones)
        {
            if (!string.IsNullOrEmpty(b.Name)) g._byName[b.Name] = b.Index;   // last wins, like the Python dict
            if (b.Parent >= 0) g.Children[b.Parent].Add(b.Index);
        }
        // parents-before-children order (the blob order usually is, but don't rely on it)
        var order = new List<int>(bones.Length);
        var seen = new bool[bones.Length];
        var chain = new List<int>();
        foreach (var b in bones)
        {
            chain.Clear();
            for (int j = b.Index; j >= 0 && !seen[j]; j = bones[j].Parent) chain.Add(j);
            for (int k = chain.Count - 1; k >= 0; k--) { seen[chain[k]] = true; order.Add(chain[k]); }
        }
        g.Order = order.ToArray();
        g.RecomputeRest();
        return g;
    }

    /// <summary>Use (pos, rot) instead of bone i's refPose as the retarget's REST (the standing hip). refPose itself
    /// (what MakePretty fills for unkeyed bones) is untouched.</summary>
    public void SetRest(int i, V3 pos, Q4 rot)
    {
        _restOverride[i] = (pos, rot);
        RecomputeRest();
    }

    public bool HasRest(int i) => _restOverride.ContainsKey(i);

    /// <summary>Stand the hip up (derived rotation; position irrelevant for hip-relative work) unless a rest override
    /// already exists — for a rig that only feeds hip-relative geometry (SkirtChains on another dancer's rig).</summary>
    public void EnsureStandingHip(string hipName)
    {
        int hi = Find(hipName);
        if (hi < 0 || HasRest(hi)) return;
        var (pos, rot) = DeriveStandingHip(hi);
        SetRest(hi, pos, rot);
    }

    private void RecomputeRest()
    {
        int n = Bones.Length;
        var rots = new Q4[n];
        var pos = new V3[n];
        for (int i = 0; i < n; i++)
        {
            bool o = _restOverride.TryGetValue(i, out var ov);
            rots[i] = o ? ov.Rot : Bones[i].Rot;
            pos[i] = o ? ov.Pos : Bones[i].Pos;
        }
        RestWPos = new V3[n]; RestWRot = new Q4[n]; RestWScale = new V3[n];
        Fk(rots, pos, RestWPos, RestWRot, RestWScale);
    }

    /// <summary>World (model-space) pos / rot / lossy scale per bone from local rotations + positions.</summary>
    public void Fk(Q4[] localRots, V3[] localPos, V3[] wp, Q4[] wr, V3[] ws)
    {
        foreach (var i in Order)
        {
            var b = Bones[i];
            if (b.Parent < 0) { wp[i] = localPos[i]; wr[i] = localRots[i]; ws[i] = b.Scale; }
            else
            {
                int p = b.Parent;
                wp[i] = wp[p] + wr[p].Rotate(ws[p].MulC(localPos[i]));
                wr[i] = wr[p] * localRots[i];
                ws[i] = ws[p].MulC(b.Scale);
            }
        }
    }

    public bool IsDescendant(int i, int anc)
    {
        for (int p = Bones[i].Parent; p >= 0; p = Bones[p].Parent) if (p == anc) return true;
        return false;
    }

    // ── standing hip (gamepose.standing_hip) ─────────────────────────────────────────────────────────────────────
    // ⚠️ The real rig's refPose is NOT standing: Hip_J (= rootBoneIndex 121) refPose puts the hip ~0.1 m below the floor
    // and lays the body along −Z (FBX Z-up bind). Position = a real game idle clip's Hip_J local T at t=0 (as_f_base_idle →
    // hip world y 0.964); rotation = refPose stood upright and squared to +Z (the idle hip carries ~14° contrapposto that
    // would otherwise leak into every frame's twist). No idle position → both derived (feet on y = 0, ~0.82 m).
    public (V3 Pos, Q4 Rot, string Source)? StandingHip(string hipName, V3? idleHipLocalPos)
    {
        int hi = Find(hipName);
        if (hi < 0) return null;
        var (pos, rot) = DeriveStandingHip(hi);
        if (idleHipLocalPos is { } ip) return (ip, rot, "position from game clip t=0, rotation derived");
        return (pos, rot, "derived from rig refPose (feet on y=0)");
    }

    /// <summary>Standing hip at an explicit world height y (rotation derived as in StandingHip). null = no hip / no
    /// Head_J + UpLegs to stand it up by.</summary>
    public (V3 Pos, Q4 Rot, string Source)? StandingHipAtY(string hipName, double y, string source)
    {
        int hi = Find(hipName);
        if (hi < 0 || !Upright(hi, out var q)) return null;
        var (pos, rot) = HipRestAtY(hi, q, y);
        return (pos, rot, source);
    }

    /// <summary>Hip height above the floor with STRAIGHT legs, from this rig's own bone lengths (mean of both sides):
    /// hip→UpLeg drop (stood-up frame) + thigh + shin + ankle height (Foot_J above Toe_J, if any). Independent of how
    /// bent the refPose legs are (the player rig's refPose knees are bent forward ~0.22 m, so "feet on y=0" from refPose
    /// sits too low). null = no hip / no leg chain.</summary>
    public double? StraightLegHipY(string hipName)
    {
        int hi = Find(hipName);
        if (hi < 0 || !Upright(hi, out var q)) return null;
        var wp = RestWPos;
        double sum = 0;
        int n = 0;
        foreach (var s in Sides)
        {
            int u = Find(s + "UpLeg_J"), k = Find(s + "Leg_J"), f = Find(s + "Foot_J"), t = Find(s + "Toe_J");
            if (u < 0 || k < 0 || f < 0) continue;
            double h = -q.Rotate(wp[u] - wp[hi]).Y + (wp[k] - wp[u]).Len + (wp[f] - wp[k]).Len;
            if (t >= 0) h += Math.Max(0.0, q.Rotate(wp[f] - wp[t]).Y);
            sum += h; n++;
        }
        return n > 0 && sum > 0 ? sum / n : null;
    }

    private static readonly string[] Sides = { "L_", "R_" };

    /// <summary>true = the rig has the hip AND Head_J + both UpLeg_J to stand it up by (Upright). false = a PARTIAL body
    /// (a monster with only a head / arms / a hip): the converter then keys no hip translation and no stand-up
    /// (VmdConverter "partial body").</summary>
    public bool CanStandUp(string hipName)
    {
        int hi = Find(hipName);
        return hi >= 0 && Upright(hi, out _);
    }

    /// <summary>Both legs' thigh → knee → foot present (UpLeg_J / Leg_J / Foot_J) — what MMD leg IK feeds.</summary>
    public bool HasLegChains()
    {
        foreach (var s in Sides)
            if (Find(s + "UpLeg_J") < 0 || Find(s + "Leg_J") < 0 || Find(s + "Foot_J") < 0) return false;
        return true;
    }

    private (V3, Q4) DeriveStandingHip(int hi)
    {
        var wp = RestWPos;
        if (!Upright(hi, out var q)) return (Bones[hi].Pos, Bones[hi].Rot);
        bool any = false;
        double low = double.PositiveInfinity;
        for (int i = 0; i < Bones.Length; i++)
        {
            var n = Bones[i].Name;
            if (n == null || !(n.EndsWith("Foot_J", StringComparison.Ordinal) || n.EndsWith("Toe_J", StringComparison.Ordinal)) || !IsDescendant(i, hi)) continue;
            any = true;
            low = Math.Min(low, q.Rotate(wp[i] - wp[hi]).Y);
        }
        if (!any) low = -wp[hi].Y;
        return HipRestAtY(hi, q, -low);
    }

    // The turn that stands the rest pose up: hip→head onto +Y, then the hips' left→right squared onto +X (faces +Z).
    // false = Head_J / an UpLeg_J missing (no turn known). A beast (tier B monster) is stood up on its hind legs this way —
    // accepted: the dance poses it like a human.
    private bool Upright(int hi, out Q4 q)
    {
        var wp = RestWPos;
        q = Q4.Identity;
        int head = Find("Head_J"), lu = Find("L_UpLeg_J"), ru = Find("R_UpLeg_J");
        if (Math.Min(head, Math.Min(lu, ru)) < 0) return false;
        var q1 = Q4.FromTo((wp[head] - wp[hi]).Norm(), new V3(0, 1, 0));
        var side = q1.Rotate(wp[ru] - wp[lu]);
        q = Q4.FromTo(new V3(side.X, 0, side.Z).Norm(), new V3(1, 0, 0)) * q1;
        return true;
    }

    // Hip LOCAL (pos, rot) that puts the stood-up hip at world (0, y, 0).
    private (V3, Q4) HipRestAtY(int hi, Q4 q, double y)
    {
        var wp = RestWPos; var wr = RestWRot;
        var wantW = new V3(0, y, 0);
        var wantR = q * wr[hi];
        int p = Bones[hi].Parent;
        if (p < 0) return (wantW, wantR);
        var rel = wr[p].Inv().Rotate(wantW - wp[p]);
        var s = RestWScale[p];
        return (new V3(rel.X / s.X, rel.Y / s.Y, rel.Z / s.Z), wr[p].Inv() * wantR);
    }
}
