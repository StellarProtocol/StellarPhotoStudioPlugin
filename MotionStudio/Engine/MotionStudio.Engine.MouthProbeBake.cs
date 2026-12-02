using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// `mpmouth play` / `blend` / `stop` (probe header: Engine.MouthProbe.cs). Our blob is created the body way
// (ApClipCreateRef = BlobAssetReference<AnimationClipBlob>.Create over the bytes) and held on the head's ECS model with
// ECSModelResourceManager.PlayClip(headUid, layer, ptr, fade, normT, speed 0, weight, mask -1, normEnd 1) EVERY rendered
// frame from the shared CameraManager.LateUpdate postfix (MotionStudio.FrameHook.cs) — the body scrub recipe. The frame
// call is one compiled static delegate (no boxing / arrays; Plugin-Performance-Rules.md §6), nothing else per frame.
// Stop = StopAnimatorLayer(headUid, layer, 0.1) + AnimHeadComp.PlayDefault(-1, false); the blob is freed 1.5 s later
// through the engine's deferred free (ECS-Animation-Rukhanka.md: never free what a layer may still sample).
//
// blend bake (1 frame = two identical keys at t 0 and 1 s, zero tangents), per bone in the union of clips a and b:
//   base B = the def clip at t 0 (per channel), else the head rig refPose, else identity / 0 / 1
//   Q: q = q_B · slerp(I, q_B⁻¹·q_a, w_a) · slerp(I, q_B⁻¹·q_b, w_b)      T / S / Euler: p = p_B + w_a(p_a − p_B) + w_b(p_b − p_B)
//   (vowel values at the clip END; a channel a clip doesn't key = its base). Muscle curves are skipped (logged).
// This is an ABSOLUTE bake — right for an Override layer; for an Additive layer (`mpmouth ctrl`) it would double the base.
internal sealed partial class MotionStudio
{
    private delegate uint MmPlayFn(uint uid, ushort layer, object ptr, float fade, float norm, float speed, float w, int mask);

    private MmPlayFn? _mmPlayFn;
    private bool _mmLateOn;
    private ApClip? _mmClip;
    private object? _mmHc;
    private uint _mmUid;
    private ushort _mmLayer;
    private float _mmW, _mmNorm, _mmFade, _mmWatchAt;
    private int _mmSlot = -1, _mmErrs, _mmSeq;
    private bool _mmErrStopped;
    private long _mmFrames;
    private string _mmDesc = "", _mmLastErr = "";

    // ── args ──────────────────────────────────────────────────────────────────────────────────────────────────────
    // `key=value` or the next bare number in `positional` order. Unparseable → default.
    private static float MmArg(List<string> args, string key, float def, string[] positional)
    {
        foreach (var a in args)
            if (a.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)
                && float.TryParse(a.AsSpan(key.Length + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var kv)) return kv;
        int want = Array.IndexOf(positional, key);
        if (want < 0) return def;
        int seen = 0;
        foreach (var a in args)
        {
            if (a.Contains('=') || !float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
            if (seen++ == want) return v;
        }
        return def;
    }

    // ── play <clip> [layer] [w] [t=] [fade=] [newhash] ────────────────────────────────────────────────────────────
    private void MmPlayCmd(int slot, List<string> args)
    {
        if (args.Count == 0) { MmLine("play: which clip? e.g. mpmouth play m_open_03 6 1"); return; }
        var t = MmResolve(slot);
        if (t == null || t.HeadUid == 0) { if (t != null) MmLine("play: head uid not found"); return; }
        string clip = args[0];
        var rest = args.GetRange(1, args.Count - 1);
        var pos = new[] { "layer", "w" };
        ushort layer = (ushort)Math.Clamp((int)MmArg(rest, "layer", 6, pos), 0, 15);
        float w = MmArg(rest, "w", 1f, pos), norm = MmArg(rest, "t", 1f, pos), fade = MmArg(rest, "fade", 0.05f, pos);
        bool newHash = rest.Exists(a => a.Equals("newhash", StringComparison.OrdinalIgnoreCase));
        string full = MmFull(t, clip);
        MmNeed(new[] { full }, "play " + clip, () =>
        {
            var b = ApClipBytes(full, force: false);
            if (b == null) { MmLine($"play: '{full}' not held / header gate failed"); return; }
            if (newHash) b[0] ^= 0x5A;   // a distinct Hash128 in case the sampler caches by clip hash
            MmStartPlay(t, b, clip + (newHash ? " (newhash)" : ""), layer, w, norm, fade);
        });
    }

    // ── blend <a> <b> <wa> <wb> [layer] [fade=] ───────────────────────────────────────────────────────────────────
    private void MmBlendCmd(int slot, List<string> args)
    {
        if (args.Count < 4) { MmLine("blend: mpmouth blend <a> <b> <wa> <wb> [layer=6]"); return; }
        var t = MmResolve(slot);
        if (t == null || t.HeadUid == 0) { if (t != null) MmLine("blend: head uid not found"); return; }
        string a = args[0], bName = args[1];
        if (!float.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var wa)
            || !float.TryParse(args[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var wb)) { MmLine("blend: weights must be numbers"); return; }
        var rest = args.GetRange(4, args.Count - 4);
        var pos = new[] { "layer" };
        ushort layer = (ushort)Math.Clamp((int)MmArg(rest, "layer", 6, pos), 0, 15);
        float fade = MmArg(rest, "fade", 0.05f, pos);
        string fa = MmFull(t, a), fb = MmFull(t, bName);
        MmNeed(new[] { fa, fb, t.DefName }, $"blend {a} {bName}", () =>
        {
            var ca = MmParse(fa, a);
            var cb = MmParse(fb, bName);
            if (ca == null || cb == null) { MmLine("blend: a clip is missing — not baked"); return; }
            var def = _apClips.ContainsKey(t.DefName) ? MmParse(t.DefName, "def") : null;
            MmRigFor(t.HeadUid);
            var blob = MmBake(ca, cb, wa, wb, def);
            if (blob == null) return;
            MmStartPlay(t, blob, $"blend {a}×{MmF(wa)} + {bName}×{MmF(wb)}", layer, 1f, 0.5f, fade);
        });
    }

    private byte[]? MmBake(MmClipData ca, MmClipData cb, float wa, float wb, MmClipData? def)
    {
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in new[] { ca, cb }) foreach (var bn in c.Bones) if (seen.Add(bn.Hex)) order.Add(bn.Hex);
        var bones = new List<ClipBone>();
        int skipped = 0;
        MmLine($"blend bake: {order.Count} bones (union), base={(def != null ? "def clip t0" : "rig refPose")}{(_mmRigByHex == null ? " — head rig n/a" : "")}");
        foreach (var hex in order)
        {
            MmBone? ba = ca.Find(hex), bb = cb.Find(hex), bd = def?.Find(hex);
            RigBone? rb = null;
            if (_mmRigByHex != null) _mmRigByHex.TryGetValue(hex, out rb);
            var bone = new ClipBone { Hash = (ba ?? bb)!.Hash };
            var sb = new StringBuilder();
            foreach (short bind in new short[] { 0, 1, 2, 4 })
            {
                bool any = false;
                for (short ch = 0; ch < 4; ch++) any |= MmCurveOf(ba, bind, ch) != null || MmCurveOf(bb, bind, ch) != null;
                if (!any) continue;
                int n = bind == 1 ? 4 : 3;
                var vb = new double[n];
                for (short ch = 0; ch < n; ch++) vb[ch] = MmBase(def, bd, rb, bind, ch);
                double[] Val(MmClipData c, MmBone? b)
                {
                    var v = new double[n];
                    for (short ch = 0; ch < n; ch++) { var cv = MmCurveOf(b, bind, ch); v[ch] = cv == null ? vb[ch] : MmAt(c, cv, c.Length); }
                    return v;
                }
                double[] va = Val(ca, ba), vv = Val(cb, bb), r = new double[n];
                if (bind == 1)
                {
                    var qb = new Q4(vb[0], vb[1], vb[2], vb[3]).Norm();
                    var qi = qb.Inv();
                    var q = (qb * Q4.Slerp(Q4.Identity, (qi * new Q4(va[0], va[1], va[2], va[3]).Norm()).Norm(), wa)
                               * Q4.Slerp(Q4.Identity, (qi * new Q4(vv[0], vv[1], vv[2], vv[3]).Norm()).Norm(), wb)).Norm();
                    r[0] = q.X; r[1] = q.Y; r[2] = q.Z; r[3] = q.W;
                }
                else for (int ch = 0; ch < n; ch++) r[ch] = vb[ch] + wa * (va[ch] - vb[ch]) + wb * (vv[ch] - vb[ch]);
                sb.Append(' ').Append(MmBind(bind)).Append('(');
                for (short ch = 0; ch < n; ch++)
                {
                    bone.Curves.Add(new ClipCurve { Binding = bind, Channel = ch, Src = new[] { r[ch], r[ch] }, Stride = 1, Comp = 0 });
                    sb.Append(ch > 0 ? "," : "").Append(MmF(r[ch]));
                }
                sb.Append(')');
            }
            foreach (var b in new[] { ba, bb }) if (b != null) foreach (var cv in b.Curves) if (cv.Binding == 3) skipped++;
            if (bone.Curves.Count == 0) continue;
            bones.Add(bone);
            MmLine($"  {hex} {MmBoneName(hex)}:{sb}");
        }
        if (skipped > 0) MmLine($"blend bake: {skipped} muscle curve(s) skipped");
        if (bones.Count == 0) { MmLine("blend bake: nothing to write"); return null; }
        try
        {
            var (seed, ord) = PerfectHash.Build(bones.ConvertAll(b => b.Hash));
            var spec = new ClipSpec
            {
                Seed = seed, Flags = ca.Flags & ~0x8u, Length = 1f, Keys = 2, Fps = 1.0, ZeroTangents = true,
                Hash = MD5.HashData(Encoding.UTF8.GetBytes($"mpmouth|{ca.Name}|{cb.Name}|{wa}|{wb}|{++_mmSeq}")),
            };
            foreach (var i in ord) spec.Bones.Add(bones[i]);
            var blob = ClipBlobWriter.Write(spec);
            MmLine($"blend bake: {spec.Bones.Count} bones written, {blob.Length} bytes, flags=0x{spec.Flags:X}");
            return blob;
        }
        catch (Exception ex) { MmLine($"blend bake: write failed {ApMsg(ex)}"); return null; }
    }

    // Base value of one channel: def clip at t 0 → rig refPose → identity / 0 / 1.
    private static double MmBase(MmClipData? def, MmBone? bd, RigBone? rb, short bind, short ch)
    {
        var cv = MmCurveOf(bd, bind, ch);
        if (def != null && cv != null) return MmAt(def, cv, 0);
        if (rb != null)
        {
            if (bind == 0) return rb.Pos[ch];
            if (bind == 1) return rb.Rot[ch];
            if (bind == 4) return rb.Scale[ch];
        }
        return bind == 1 ? (ch == 3 ? 1 : 0) : bind == 4 ? 1 : 0;
    }

    // ── start / per frame / stop ──────────────────────────────────────────────────────────────────────────────────
    private void MmStartPlay(MmTarget t, byte[] blob, string desc, ushort layer, float w, float norm, float fade)
    {
        if (MmBindPlay() == null) { MmLine("play: PlayClip not bindable"); return; }
        if (!MpLateInstallHook()) { MmLine("play: per-frame hook unavailable (CameraManager.LateUpdate) — not played"); return; }
        string name = $"mm:{++_mmSeq}";
        var c = ApClipCreateRef(blob, name, "mpmouth " + desc);
        if (c == null) { MmLine("play: BlobAssetReference.Create failed (details with Stellar diagnostics on)"); return; }
        _apClips[name] = c;
        var old = _mmClip;
        if (old != null && (_mmUid != t.HeadUid || _mmLayer != layer))
        {
            try { ApStopLayer(_mmUid, _mmLayer, 0.1f); } catch (Exception ex) { MmLine($"play: old layer stop failed {ApMsg(ex)}"); }
        }
        if (_mmSlot >= 0 && _mmSlot != t.Slot && MpDancerAt(_mmSlot)?.Face is { } of) MpFaceResend(of);
        _mmClip = c;
        _mmHc = t.Hc;
        _mmUid = t.HeadUid;
        _mmLayer = layer;
        _mmW = w; _mmNorm = Math.Clamp(norm, 0f, 1f); _mmFade = Math.Max(0f, fade);
        _mmSlot = t.Slot;
        _mmDesc = desc;
        _mmFrames = 0; _mmErrs = 0; _mmLastErr = ""; _mmErrStopped = false;
        _mmWatchAt = _services.Framework.TimeNow + 1f;
        _apLayerClip[(t.HeadUid, layer)] = name;   // engine dispose stops it; ApClipRemove won't free a playing layer
        if (old != null) MmFreeLater(old);
        _mmLateOn = true;
        MpLateSync();
        MmLine($"PLAYING '{desc}' on {t.Who} head uid={t.HeadUid} layer={layer} w={MmF(w)} normT={MmF(_mmNorm)} fade={MmF(_mmFade)} " +
               $"blob=0x{(long)c.Root:X} ({blob.Length} B) every rendered frame — `mpmouth state` / `mpmouth stop`");
    }

    // Per rendered frame (FrameHook.cs MpLateFrame): ONE compiled static call, no allocation on the success path.
    private void MmFrame()
    {
        var c = _mmClip;
        if (c == null || _mmPlayFn == null) return;
        try { _mmPlayFn(_mmUid, _mmLayer, c.Ptr, _mmFade, _mmNorm, 0f, _mmW, -1); _mmFrames++; }
        catch (Exception ex)
        {
            _mmLastErr = ApMsg(ex);
            if (++_mmErrs >= 3) { _mmLateOn = false; _mmErrStopped = true; MpLateSync(); }   // reported + stopped by MmPlayWatch
        }
    }

    // Engine poll while playing: report a frame-error stop; at 1 Hz re-check the target still has this head uid.
    private void MmPlayWatch()
    {
        if (_mmErrStopped) { MmStop($"3 PlayClip errors, last: {_mmLastErr}"); return; }
        float now = _services.Framework.TimeNow;
        if (now < _mmWatchAt) return;
        _mmWatchAt = now + 1f;
        uint uid = 0;
        try
        {
            var model = MmModelOf(_mmSlot);
            var hc = model == null ? null : ApFaceHeadComp(model);
            var ecs = hc == null ? null : ApCastIfRuntime(hc, "Panda.ZGame.ECSAnimHeadComp");
            var ctrl = ecs == null ? null : ApGet(ecs, "controller_");
            if (ctrl != null && ApGet(ctrl, "ecsUID_") is uint u) uid = u;
        }
        catch { uid = 0; }
        if (uid != _mmUid) MmStop($"target's head uid is now {uid} (was {_mmUid}) — model gone or reloaded");
    }

    private void MmStop(string why)
    {
        var c = _mmClip;
        if (c == null) { MmLine("stop: nothing playing"); return; }
        _mmLateOn = false;
        MpLateSync();
        try { ApStopLayer(_mmUid, _mmLayer, 0.1f); } catch (Exception ex) { MmLine($"stop: StopAnimatorLayer failed {ApMsg(ex)}"); }
        try { if (_mmHc != null) ApCall(_mmHc, "PlayDefault", -1f, false); } catch (Exception ex) { MmLine($"stop: PlayDefault failed {ApMsg(ex)}"); }
        MmFreeLater(c);
        if (MpDancerAt(_mmSlot)?.Face is { } f) MpFaceResend(f);   // the Face chip re-sends every layer on its next tick
        MmLine($"stopped '{_mmDesc}' ({why}) after {_mmFrames} frames, {_mmErrs} errors; blob freed in 1.5 s");
        _mmClip = null; _mmHc = null; _mmSlot = -1;
    }

    // Drop our blob from the held set and free it after the layer has faded out and settled.
    private void MmFreeLater(ApClip c)
    {
        _apClips.Remove(c.Name);
        var keys = new List<(uint, ushort)>();
        foreach (var kv in _apLayerClip) if (kv.Value == c.Name) keys.Add(kv.Key);
        foreach (var k in keys) _apLayerClip.Remove(k);
        _apClipFree.Add((_services.Framework.TimeNow + 1.5f, c));
    }

    // Plugin dispose: stop drawing, stop the layer, normal face back; the blob stays in _apClips → leaked by ApClipDispose.
    private void MmDispose()
    {
        _mmAfter = null;
        if (_mmClip == null) return;
        _mmLateOn = false;
        MpLateSync();
        try { ApStopLayer(_mmUid, _mmLayer, 0f); } catch { }
        try { if (_mmHc != null) ApCall(_mmHc, "PlayDefault", -1f, false); } catch { }
        _mmClip = null; _mmHc = null; _mmSlot = -1;
    }

    // PlayClip compiled with every float a parameter (MpPlayFast bakes weight 1; the probe needs w). Cold, once.
    private MmPlayFn? MmBindPlay()
    {
        if (_mmPlayFn != null) return _mmPlayFn;
        var api = ApClipApiGet();
        if (api == null) return null;
        try
        {
            var ps = api.PlayClip.GetParameters();
            var uid = Expression.Parameter(typeof(uint), "uid");
            var layer = Expression.Parameter(typeof(ushort), "layer");
            var ptr = Expression.Parameter(typeof(object), "ptr");
            var fade = Expression.Parameter(typeof(float), "fade");
            var norm = Expression.Parameter(typeof(float), "norm");
            var speed = Expression.Parameter(typeof(float), "speed");
            var w = Expression.Parameter(typeof(float), "w");
            var mask = Expression.Parameter(typeof(int), "mask");
            var call = Expression.Call(api.PlayClip,
                Expression.Convert(uid, ps[0].ParameterType), Expression.Convert(layer, ps[1].ParameterType),
                Expression.Convert(ptr, ps[2].ParameterType), Expression.Convert(fade, ps[3].ParameterType),
                Expression.Convert(norm, ps[4].ParameterType), Expression.Convert(speed, ps[5].ParameterType),
                Expression.Convert(w, ps[6].ParameterType), Expression.Convert(mask, ps[7].ParameterType),
                Expression.Constant(1f, ps[8].ParameterType));
            Expression body = api.PlayClip.ReturnType == typeof(uint) ? call : Expression.Block(call, Expression.Constant(0u));
            _mmPlayFn = Expression.Lambda<MmPlayFn>(body, uid, layer, ptr, fade, norm, speed, w, mask).Compile();
        }
        catch (Exception ex) { MmLine($"PlayClip bind failed {ApMsg(ex)}"); }
        return _mmPlayFn;
    }
}
