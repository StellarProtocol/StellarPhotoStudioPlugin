using System;
using System.Linq.Expressions;
using System.Reflection;

namespace Stellar.PhotoStudio;

// Motion Studio — FACE call bindings (MotionStudio.Face.cs has the mapping, per-tick apply and restore). Every
// per-tick game call is a compiled typed delegate bound once (Plugin-Performance-Rules.md §6), never MethodInfo.Invoke:
//   single  AnimHeadCompBase.PlayManualClip(string, int layer, float w, float fade, float last, bool stay) — the Anim
//           Probe's ApFaceBind (Engine/MotionStudio.Engine.FaceHold.cs), cached per head-comp wrapper type.
//   multi   AnimHeadCompBase.PlayManualClips(ZList<string>, ZList<float>, int layer, float fade, float last, bool stay)
//           (dump.cs 246763). ZList<T> (ZUtil.Pool.Collections) has a PRIVATE ctor → instances come from its static
//           Rent(capacity, recyclePooledObj). The lists are rebuilt (Clear + Add) only when the SET of active clips of
//           the layer changes (MpFace.Mask); otherwise only the weights are overwritten in place through ZList<float>'s
//           Item setter (set_Item, bound) — so the clip names are NOT re-marshalled to IL2CPP strings every send (each
//           Add(string) allocates a native string). Any failure (bind or call) sets _mpFaceMultiBroken → single from
//           then on (logged once). Bound at attach (Face.cs), never inside the timed send.
// ⚠ With a layer != -1 the game plays ONLY names[0] at weights[0] (disassembly 11-18, Face.cs header) — multi is kept as
// a comparison mode, single is the default.
// single still marshals its one clip name per call (string param via the wrapper; 0 B managed / 0.022 ms measured).
internal sealed partial class MotionStudio
{
    private ApFacePlayFn? _mpFacePlay;
    private Type? _mpFacePlayType;

    private delegate void MpFaceMultiFn(object comp, object names, object weights, int layer, float fade, float last, bool stay);
    private MpFaceMultiFn? _mpFaceMultiFn;
    private Type? _mpFaceMultiType;
    private bool _mpFaceMultiTried;
    private Func<object>? _mpFaceRentNames, _mpFaceRentWeights;
    private Action<object>? _mpFaceClearN;         // one per list type (ZList<string> / ZList<float>)
    private Action<object>? _mpFaceClearW;
    private Action<object, string>? _mpFaceAddName;
    private Action<object, float>? _mpFaceAddWeight;
    private Action<object, int, float>? _mpFaceSetWeight;

    private bool MpFaceBindPlay(object hc)
    {
        var t = hc.GetType();
        if (_mpFacePlay != null && _mpFacePlayType == t) return true;
        _mpFacePlay = ApFaceBind(hc);
        _mpFacePlayType = _mpFacePlay != null ? t : null;
        return _mpFacePlay != null;
    }

    // Every clip of the layer with weight > 0 (none → the first at 0 = neutral) in one PlayManualClips.
    private bool MpFaceSendMulti(MpFace f, int li, int layer, float[] w)
    {
        if (!MpFaceBindMulti(f.Hc)) { MpFaceMultiFail("bind failed"); return MpFaceSendSingle(f, li, layer, w); }
        try
        {
            // Active set = USED clips of the layer with weight > 0 (none → the first at 0 = neutral). 28 clips ≤ 32 → an
            // int mask over the global clip index.
            int mask = 0, first = -1;
            for (int c = 0; c < w.Length; c++)
            {
                if (MpFaceClipLayer[c] != layer || !f.Use[c]) continue;
                if (first < 0) first = c;
                if (w[c] > 0.001f) mask |= 1 << c;
            }
            if (mask == 0) { if (first < 0) return false; mask = 1 << first; }
            var names = f.Names[li] ??= _mpFaceRentNames!();
            var weights = f.Weights[li] ??= _mpFaceRentWeights!();
            if (mask != f.Mask[li])
            {
                f.Mask[li] = -1;   // unknown until the rebuild completes
                _mpFaceClearN!(names);
                _mpFaceClearW!(weights);
                for (int c = 0; c < w.Length; c++)
                {
                    if ((mask & (1 << c)) == 0) continue;
                    _mpFaceAddName!(names, f.Full[c]);
                    _mpFaceAddWeight!(weights, w[c] > 0.001f ? w[c] : 0f);
                }
                f.Mask[li] = mask;
            }
            else
            {
                for (int c = 0, k = 0; c < w.Length; c++)
                    if ((mask & (1 << c)) != 0) _mpFaceSetWeight!(weights, k++, w[c] > 0.001f ? w[c] : 0f);
            }
            _mpFaceMultiFn!(f.Hc, names, weights, layer, 0f, -1f, true);
            return true;
        }
        catch (Exception ex)
        {
            f.Mask[li] = -1;
            MpFaceMultiFail(ApMsg(ex));
            return MpFaceSendSingle(f, li, layer, w);
        }
    }

    private void MpFaceMultiFail(string why)
    {
        if (_mpFaceMultiBroken) return;
        _mpFaceMultiBroken = true;
        ApLine($"[MpFace] PlayManualClips (multi) unusable ({why}) — falling back to single (strongest clip per layer)");
    }

    private bool MpFaceBindMulti(object hc)
    {
        var t = hc.GetType();
        if (_mpFaceMultiFn != null && _mpFaceMultiType == t) return true;
        if (_mpFaceMultiTried && _mpFaceMultiType == t) return false;
        _mpFaceMultiTried = true;
        _mpFaceMultiType = t;
        _mpFaceMultiFn = null;
        try
        {
            var mi = ApFindMethod(t, "PlayManualClips", 6, ApInst, "ZList`1");
            if (mi == null) { ApLine("[MpFace] PlayManualClips(ZList<string>, ZList<float>, int, float, float, bool) not found"); return false; }
            var ps = mi.GetParameters();
            Type ln = ps[0].ParameterType, lw = ps[1].ParameterType;
            _mpFaceRentNames = MpFaceBindRent(ln);
            _mpFaceRentWeights = MpFaceBindRent(lw);
            _mpFaceClearN = MpFaceBindClear(ln);
            _mpFaceClearW = MpFaceBindClear(lw);
            _mpFaceAddName = MpFaceBindAdd<string>(ln);
            _mpFaceAddWeight = MpFaceBindAdd<float>(lw);
            _mpFaceSetWeight = MpFaceBindSetItem(lw);

            var c = Expression.Parameter(typeof(object), "comp");
            var names = Expression.Parameter(typeof(object), "names");
            var weights = Expression.Parameter(typeof(object), "weights");
            var layer = Expression.Parameter(typeof(int), "layer");
            var fade = Expression.Parameter(typeof(float), "fade");
            var last = Expression.Parameter(typeof(float), "last");
            var stay = Expression.Parameter(typeof(bool), "stay");
            var call = Expression.Call(Expression.Convert(c, mi.DeclaringType!), mi,
                Expression.Convert(names, ln), Expression.Convert(weights, lw),
                Expression.Convert(layer, ps[2].ParameterType), Expression.Convert(fade, ps[3].ParameterType),
                Expression.Convert(last, ps[4].ParameterType), Expression.Convert(stay, ps[5].ParameterType));
            _mpFaceMultiFn = Expression.Lambda<MpFaceMultiFn>(call, c, names, weights, layer, fade, last, stay).Compile();
            ApLine($"[MpFace] PlayManualClips bound ({ln.Name}<{ln.GetGenericArguments()[0].Name}>, {lw.Name}<{lw.GetGenericArguments()[0].Name}>)");
            return true;
        }
        catch (Exception ex)
        {
            ApLine($"[MpFace] PlayManualClips bind failed: {ApMsg(ex)}");
            _mpFaceMultiFn = null;
            return false;
        }
    }

    // static ZList<T>.Rent(int capacity = 8, bool recyclePooledObj = false)
    private static Func<object> MpFaceBindRent(Type list)
    {
        MethodInfo? rent = null;
        foreach (var m in list.GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (m.Name == "Rent" && m.GetParameters().Length == 2) { rent = m; break; }
        if (rent == null) throw new MissingMethodException(list.FullName, "Rent");
        var ps = rent.GetParameters();
        var body = Expression.Convert(Expression.Call(rent, Expression.Constant(8, ps[0].ParameterType),
            Expression.Constant(false, ps[1].ParameterType)), typeof(object));
        return Expression.Lambda<Func<object>>(body).Compile();
    }

    private static Action<object> MpFaceBindClear(Type list)
    {
        var mi = list.GetMethod("Clear", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)
                 ?? throw new MissingMethodException(list.FullName, "Clear");
        var o = Expression.Parameter(typeof(object), "o");
        return Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(o, list), mi), o).Compile();
    }

    // ZList<float>.Item setter — set_Item(int, float) (dump.cs 1619063: `T Item { get; set; }`), in-place weight write.
    private static Action<object, int, float> MpFaceBindSetItem(Type list)
    {
        MethodInfo? set = null;
        foreach (var m in list.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (m.Name == "set_Item" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(int)) { set = m; break; }
        if (set == null) throw new MissingMethodException(list.FullName, "set_Item");
        var o = Expression.Parameter(typeof(object), "o");
        var i = Expression.Parameter(typeof(int), "i");
        var v = Expression.Parameter(typeof(float), "v");
        var pt = set.GetParameters()[1].ParameterType;
        Expression arg = pt == typeof(float) ? v : Expression.Convert(v, pt);
        return Expression.Lambda<Action<object, int, float>>(Expression.Call(Expression.Convert(o, list), set, i, arg), o, i, v).Compile();
    }

    // Add(T): T is the interop element type (string / float); Convert covers an Il2CppSystem.String implicit operator.
    private static Action<object, TV> MpFaceBindAdd<TV>(Type list)
    {
        MethodInfo? add = null;
        foreach (var m in list.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (m.Name == "Add" && m.GetParameters().Length == 1) { add = m; break; }
        if (add == null) throw new MissingMethodException(list.FullName, "Add");
        var o = Expression.Parameter(typeof(object), "o");
        var v = Expression.Parameter(typeof(TV), "v");
        var pt = add.GetParameters()[0].ParameterType;
        Expression arg = pt == typeof(TV) ? v : Expression.Convert(v, pt);
        return Expression.Lambda<Action<object, TV>>(Expression.Call(Expression.Convert(o, list), add, arg), o, v).Compile();
    }
}
