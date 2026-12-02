using System;
using System.Reflection;

namespace Stellar.PhotoStudio;

// Motion Studio — FACE per-region clip prefixes (MotionStudio.Face.cs builds the prefixed clip names from them).
// Why: head clips are `<prefix><short>` and the prefix is per face type. Until 11-20 one prefix was derived from the eye base
// clip (GetEyeBaseClipName() minus "def", e.g. as_f_emo_f100-03_) and used for every layer. The S4 model attrs
// EModelAnimHead{Base,Eye,Brow,Mouth}Prefix = 1130..1133 (dump.cs 178647) and FaceTable's separate eye/brow/mouth variants
// say a face can mix types per region (Face-Expression-Animation.md "Full head-clip inventory"), so a brow clip may need a
// different prefix than the eye. Read here once per attach (cold — reflection is fine):
//   ZModel.GetLuaAttr(EAttrModelType) → IAttr (dump.cs 262383; ZModel, not ZEntity, so photo copies work too) → TryCast to
//   Zproto.StringAttr (: ZAttr<string>) → Value. GetAttr<string> is NOT instantiated for EAttrModelType (only bool/int/
//   object/float) — never GetAttr<object> (Plugin-Performance-Rules.md).
// The value's format is unverified in-game: only an "as_…" string is used (a missing trailing "_" is added); anything
// else — empty, unreadable, another shape — falls back to the eye-base-clip prefix and the raw value is logged. If a
// region prefix is wrong its clips fail to load, and FacePreload.cs retries each one with the fallback prefix.
internal sealed partial class MotionStudio
{
    private const int MpAttrEyePrefix = 1131, MpAttrBrowPrefix = 1132, MpAttrMouthPrefix = 1133;

    /// <summary>Fill f.LayerPrefix (per EAnimHeadLayerBase) and return the log text for the `[MpFace] ok prefix=` line.</summary>
    private string MpFaceResolvePrefixes(MpFace f, object model)
    {
        Array.Fill(f.LayerPrefix, f.Prefix);
        MethodInfo? mi = null;
        string err = "";
        try { mi = ApFindMethod(model.GetType(), "GetLuaAttr", 1, ApInst, "EAttrModelType"); }
        catch (Exception ex) { err = ApMsg(ex); }
        if (mi == null) return $"{f.Prefix} (single — ZModel.GetLuaAttr(EAttrModelType) not found{(err.Length > 0 ? " " + err : "")})";

        string eye = MpFaceRegion(f, model, mi, MpAttrEyePrefix, 2);
        string brow = MpFaceRegion(f, model, mi, MpAttrBrowPrefix, 1);
        string mouth = MpFaceRegion(f, model, mi, MpAttrMouthPrefix, 3);
        return $"{f.Prefix} eye={eye} brow={brow} mouth={mouth}";
    }

    // One region: attr string → f.LayerPrefix[layer] when usable. Returns "<prefix> (attr|base: why)".
    private static string MpFaceRegion(MpFace f, object model, MethodInfo getLuaAttr, int attr, int layer)
    {
        string? raw;
        try
        {
            var ia = getLuaAttr.Invoke(model, new[] { Enum.ToObject(getLuaAttr.GetParameters()[0].ParameterType, attr) });
            var sa = ia == null ? null : ApCastIfRuntime(ia, "Zproto.StringAttr");
            if (ia != null && sa == null) return $"base (attr {attr} is {ApRtType(ia)}, not StringAttr)";
            raw = sa == null ? null : ApGet(sa, "Value") as string;
        }
        catch (Exception ex) { return $"base (attr {attr} read failed {ApMsg(ex)})"; }
        if (string.IsNullOrEmpty(raw)) return $"base (attr {attr} empty)";
        raw = raw.Trim();
        if (!raw.StartsWith("as_", StringComparison.Ordinal)) return $"base (attr {attr}='{raw}' not a clip prefix)";
        string p = raw.EndsWith("_", StringComparison.Ordinal) ? raw : raw + "_";
        f.LayerPrefix[layer] = p;
        return p == f.Prefix ? "same" : $"{p} (attr)";
    }
}
