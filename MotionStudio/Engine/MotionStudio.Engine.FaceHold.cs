using System;
using System.Linq.Expressions;

namespace Stellar.PhotoStudio;

// Motion Studio engine — the compiled AnimHeadCompBase.PlayManualClip call the VMD face (MotionStudio.Face*.cs) drives
// every tick (route proven by the Experiment Anim Probe's face hold / sweep runs, which were not ported). Bound ONCE into a
// typed delegate (no object[] / float boxing per call); the clip-name string still marshals to an IL2CPP string per call.
internal sealed partial class MotionStudio
{
    private delegate void ApFacePlayFn(object comp, string clip, int layer, float w, float fade, float last, bool stay);

    // Compiled call: comp.PlayManualClip(clip, layer, w, fade, last, stay) on the declared AnimHeadCompBase wrapper.
    private ApFacePlayFn? ApFaceBind(object hc)
    {
        var mi = ApFindMethod(hc.GetType(), "PlayManualClip", 6, ApInst, "String");
        if (mi == null) { ApLine("PlayManualClip(string,int,float,float,float,bool) not found"); return null; }
        try
        {
            var ps = mi.GetParameters();
            var c = Expression.Parameter(typeof(object), "comp");
            var clip = Expression.Parameter(typeof(string), "clip");
            var layer = Expression.Parameter(typeof(int), "layer");
            var w = Expression.Parameter(typeof(float), "w");
            var fade = Expression.Parameter(typeof(float), "fade");
            var last = Expression.Parameter(typeof(float), "last");
            var stay = Expression.Parameter(typeof(bool), "stay");
            var call = Expression.Call(Expression.Convert(c, mi.DeclaringType!), mi,
                Expression.Convert(clip, ps[0].ParameterType), Expression.Convert(layer, ps[1].ParameterType),
                Expression.Convert(w, ps[2].ParameterType), Expression.Convert(fade, ps[3].ParameterType),
                Expression.Convert(last, ps[4].ParameterType), Expression.Convert(stay, ps[5].ParameterType));
            return Expression.Lambda<ApFacePlayFn>(call, c, clip, layer, w, fade, last, stay).Compile();
        }
        catch (Exception ex)
        {
            ApLine($"PlayManualClip bind failed ({ApMsg(ex)}) — using reflection");
            return (o, s, l, wt, f, la, st) => mi.Invoke(o, new object[] { s, l, wt, f, la, st });
        }
    }
}
