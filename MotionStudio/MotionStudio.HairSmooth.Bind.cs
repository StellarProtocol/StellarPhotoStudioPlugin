using System;
using System.Collections.Generic;
using System.Text;
using N = System.Numerics;

namespace Stellar.PhotoStudio;

// Motion Studio hair smoothing — the COLD half (MotionStudio.HairSmooth.cs has the why + the per-frame half): dancer → its
// hair / cloth chains, and each chain entity's originals. Runs at bind / rebind (≤ 1/s) and at restore only — reflection
// and allocation are fine here.
//
// Dancer → chains (no direct link on the chain): the dancer's model parts each have their own ECS uid — body =
// ECSZModelGameObject.ECSUid (d.Uid), head = ZModel.HeadComp.HeadGameObject, hair = ZModel.HairComp.HairGameObject
// (HairCompBase 249163; hair is its own ECS model). Render entities ECSModelComponent{uid @0} +
// AnimatedSkinnedMeshComponent{animatedRigEntity @0} → rig entity; chain = DynamicbonejobComponent{rigEntity @0} on that rig
// (same route as ClothColliders / LayerRead, via the read-only chunk walk of MotionStudio.EcsRaw.cs). Fallback for a dancer
// with no hair-uid chains: unmatched chains whose root (+0x3C) is within HsNearHead of one of its head chains' roots.
internal sealed partial class MotionStudio
{
    private void HsBind()
    {
        var x = MpEcsOpen(out var err);
        if (x == null) { HsBindFailed("ECS open failed: " + err); return; }

        // 1. every driven dancer's part uids (body / head / hair).
        var uidKind = new Dictionary<uint, (int slot, string kind)>();
        int first = -1;
        string uidNote = "";
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null || !d.Driven || d.Uid == 0) continue;
            var model = d.IsYou ? MpPlayerModel() : d.Model;
            uint head = model == null ? 0 : HsPartUid(model, "HeadComp", "HeadGameObject");
            uint hair = model == null ? 0 : HsPartUid(model, "HairComp", "HairGameObject");
            uidKind[d.Uid] = (i, "body");
            if (head != 0 && head != d.Uid) uidKind[head] = (i, "head");
            if (hair != 0 && hair != d.Uid && hair != head) uidKind[hair] = (i, "hair");
            if (first < 0) { first = i; uidNote = $"{MpSlotName(i)}: body={d.Uid} head={head} hair={hair}{(model == null ? " (no model)" : "")}"; }
        }
        if (first < 0) { HsBindFailed("no driven dancer with an ECS uid"); return; }

        // 2. render entities of those uids → their rig entities.
        var rigOf = new Dictionary<long, (int slot, string kind)>();
        int renders = 0;
        foreach (var c in MpQueryChunks(x, "ECSModel.ECSModelComponent"))
        {
            int cm = MpCol(x, c, "ECSModel.ECSModelComponent", 0x50), cs = MpCol(x, c, "ECSModel.AnimatedSkinnedMeshComponent", 0x28);
            if (cm < 0 || cs < 0) continue;
            for (int i = 0; i < c.Count; i++)
            {
                renders++;
                if (uidKind.TryGetValue((uint)MpI32(MpAddr(c, cm, i)), out var v)) rigOf[MpEnt(MpAddr(c, cs, i))] = v;
            }
        }

        // 3. every chain in the world: matched by its rigEntity, else kept for the near-head fallback.
        var all = new List<HsChain>();
        var loose = new List<(HsChain c, N.Vector3 root)>();
        var ranges = new List<(long a, long len)>();
        int total = 0;
        string sizeErr = "";
        int ti = MpTi(x, HsDjc);
        foreach (var c in MpQueryChunks(x, HsDjc))
        {
            int col = -1;
            for (int j = 0; j < c.Types.Length; j++)
                if (c.Types[j] == ti) { col = j; break; }
            if (col < 0) continue;
            // A layout change (new game build) shows here first: refuse to write into a component we don't know.
            if (c.SizeOfs[col] < HsDjcSzMin || c.SizeOfs[col] > HsDjcSzMax) { sizeErr = $"DynamicbonejobComponent column size {c.SizeOfs[col]} (expected 0x{HsDjcSzMax:X})"; continue; }
            int pcol = MpCol(x, c, HsPtb, HsPtbSz, buffer: true);   // the chain's own particle buffer; -1 = none (rate only)
            long end = 0;
            for (int j = 0; j < c.Offsets.Length; j++) end = Math.Max(end, c.Offsets[j] + (long)c.Capacity * c.SizeOfs[j]);
            int range = -1;
            for (int i = 0; i < c.Count; i++)
            {
                total++;
                long comp = MpAddr(c, col, i), rig = MpEnt(comp);
                if (range < 0) { range = ranges.Count; ranges.Add((c.Buffer, Math.Max(end, 8))); }
                var ch = new HsChain { Key = MpEntityAt(c, i), EntAddr = MpAddr(c, 0, i), Comp = comp, Range = range, Rate0 = MpF32(comp + HsRateOff),
                                      Hdr = pcol < 0 ? 0 : MpAddr(c, pcol, i) };
                if (rigOf.TryGetValue(rig, out var v)) { ch.Slot = v.slot; ch.Kind = v.kind; all.Add(ch); }
                else loose.Add((ch, MpV3(comp + HsRootOff)));
            }
        }

        // 4. near-head fallback: a dancer with head chains but no hair-uid chains claims loose chains rooted at its head.
        int nearHead = HsNearHeadClaim(all, loose);
        if (all.Count == 0)
        {
            HsBindFailed($"no chains for the dancers (first {uidNote}). Tried uid → ECSModelComponent.uid render entities " +
                         $"({renders} seen) → AnimatedSkinnedMeshComponent.animatedRigEntity ({rigOf.Count} rig(s) for our uids) → " +
                         $"DynamicbonejobComponent.rigEntity ({total} chains in the world). {sizeErr} {x.LastErr}".TrimEnd());
            return;
        }

        HsBeforeRebind(all);   // a dropped dancer's chains get their originals (old ranges still current here)

        // Live arrays for the per-frame half.
        _hsRangeA = new long[ranges.Count]; _hsRangeL = new long[ranges.Count];
        _hsRangeFrame = new int[ranges.Count]; _hsRangeOk = new bool[ranges.Count];
        for (int r = 0; r < ranges.Count; r++) { _hsRangeA[r] = ranges[r].a; _hsRangeL[r] = ranges[r].len; _hsRangeFrame[r] = int.MinValue; }
        _hsAll.Clear();
        _hsAll.AddRange(all);
        HsAttach();
        bool rebind = _hsBound;
        _hsBound = true; _hsLost = false; _hsBindTries = 0;
        _hsLaid = HsLaidCount();
        if (rebind) { _hsRebinds++; return; }
        MsInfo($"[HairSmooth] bound: {HsKindCounts(all)} on {uidKind.Count} part uids ({uidNote}); world {total} chains, " +
               $"{renders} render entities; near-head {nearHead}");
    }

    private void HsBindFailed(string why)
    {
        _hsBindTries++;
        _hsBound = false;
        _hsFailWhy = why;
    }

    private static uint HsPartUid(object model, string comp, string go)
    {
        try
        {
            var c = ApGet(model, comp);
            var g = c == null ? null : ApGet(c, go);
            var e = g == null ? null : ApCastIfRuntime(g, "Panda.ZGame.ECSZModelGameObject");
            return e != null && ApGet(e, "ECSUid") is uint u ? u : 0;
        }
        catch { return 0; }
    }

    private static int HsNearHeadClaim(List<HsChain> all, List<(HsChain c, N.Vector3 root)> loose)
    {
        int n = 0;
        var slots = new HashSet<int>();
        foreach (var c in all) if (c.Kind == "head") slots.Add(c.Slot);
        foreach (var c in all) if (c.Kind == "hair") slots.Remove(c.Slot);
        foreach (int s in slots)
        {
            var heads = new List<N.Vector3>();
            foreach (var c in all) if (c.Slot == s && c.Kind == "head") heads.Add(MpV3(c.Comp + HsRootOff));
            foreach (var (c, root) in loose)
            {
                if (c.Kind.Length != 0) continue;
                foreach (var h in heads)
                    if (N.Vector3.Distance(h, root) <= HsNearHead) { c.Slot = s; c.Kind = "near-head"; all.Add(c); n++; break; }
            }
        }
        return n;
    }

    private static string HsKindCounts(List<HsChain> all)
    {
        var d = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in all) d[c.Kind] = d.TryGetValue(c.Kind, out var n) ? n + 1 : 1;
        var sb = new StringBuilder();
        foreach (var kv in d) sb.Append(sb.Length > 0 ? ", " : "").Append(kv.Key).Append(' ').Append(kv.Value);
        return sb.ToString();
    }

    // Before the chain list is replaced: chains no longer bound (a dancer dropped while others play on) get their originals.
    private void HsBeforeRebind(List<HsChain> next)
    {
        if (_hsState.Count == 0 || _hsAll.Count == 0) return;
        var keep = new HashSet<long>();
        foreach (var c in next) keep.Add(c.Key);
        int frame = UnityEngine.Time.frameCount;
        foreach (var c in _hsAll)
            if (!keep.Contains(c.Key) && c.Hs is { } s && (s.RateWritten || s.ParamsWritten) && HsLive(c, frame))
                HsRestoreChain(c, s);
    }

    // After the chain list is set: attach / capture each chain's originals — once per entity per Play, so a rebind after
    // our writes never takes our own values for the game's.
    private void HsAttach()
    {
        foreach (var c in _hsAll)
        {
            if (!_hsState.TryGetValue(c.Key, out var s)) { s = HsCapture(c); _hsState[c.Key] = s; }
            c.Hs = s;
        }
    }

    private HsState HsCapture(HsChain c)
    {
        long f = c.Comp + HsForceOff;
        var s = new HsState { Rate0 = c.Rate0, F0x = MpF32(f), F0y = MpF32(f + 4), F0z = MpF32(f + 8) };
        s.Skip = !(s.Rate0 > 0f) || float.IsNaN(s.Rate0);
        if (c.Hdr == 0) { _hsNoBuf++; return s; }
        int len = HsBuf(c, s, int.MaxValue, out var data);
        int n = Math.Min(len, MpI32(c.Comp + HsPCountOff));
        if (n <= 0) { _hsNoBuf++; return s; }
        var d = new float[n]; var e = new float[n]; var ine = new float[n];
        for (int k = 0; k < n; k++)
        {
            long a = data + (long)k * HsPtbSz;
            d[k] = MpF32(a + HsPDamp); e[k] = MpF32(a + HsPElast); ine[k] = MpF32(a + HsPInert);
            float st = MpF32(a + HsPStiff);
            if (!HsUnit(d[k]) || !HsUnit(e[k]) || !HsUnit(ine[k]) || !HsUnit(st)) { _hsBad++; return s; }   // layout doubt → rate only
            if (MpI32(a + HsPIndex) != k) _hsIdxOff++;   // reported only (m_Index is expected to equal the element index)
        }
        s.N = n; s.D0 = d; s.E0 = e; s.I0 = ine;
        s.Dw = new float[n]; s.Ew = new float[n]; s.Iw = new float[n];
        _hsParticles += n;
        return s;
    }

    private static bool HsUnit(float v) => v >= 0f && v <= 1f;   // false for NaN

    // Particle data of the chain → element count usable (min of buffer length and `want` = the captured N).
    // 0 = no buffer / not writable. The header is in the chunk (validated by HsLive this frame); the heap block is
    // VirtualQuery'd only when the header's pointer / length differ from the last validated pair.
    private static int HsBuf(HsChain c, HsState s, int want, out long data)
    {
        data = 0;
        if (c.Hdr == 0 || want <= 0) return 0;
        long p = MpI64(c.Hdr);
        int len = MpI32(c.Hdr + 8), cap = MpI32(c.Hdr + 12);
        if (len <= 0 || len > 4096 || cap < len) return 0;
        long d = p != 0 ? p : c.Hdr + 16;
        if (d != s.BufPtr || len != s.BufLen)
        {
            if (!MpWritable(d, (long)len * HsPtbSz)) { s.BufPtr = 0; s.BufLen = 0; return 0; }
            s.BufPtr = d; s.BufLen = len;
        }
        data = d;
        return Math.Min(len, want);
    }
}
