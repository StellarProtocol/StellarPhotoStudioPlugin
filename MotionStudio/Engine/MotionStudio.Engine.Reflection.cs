using System;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — reflection plumbing. The Experiment project references no game interop assemblies, so every game type
// is found by name (StellarInterop.FindType) and its members looked up here. Cold paths (one command) use plain
// PropertyInfo/MethodInfo lookups; the per-tick `rot` driver pre-resolves its MethodInfos + arg arrays once
// (Engine/MotionStudio.Engine.Rot.cs).
//
// ⚠️ Il2CppInterop hands back a wrapper of the DECLARED type, not the runtime one: ZModel.ModelGoComp comes back as
// ModelGoCompBase even when it is an ECSModelGoComp, and ModelGoCompBase.ModelGameObject as ZModelGameObjectBase.
// So `obj.GetType()` lies — the real type is read from the IL2CPP object (GetIl2CppType) and subclass members are
// reached only after Il2CppObjectBase.TryCast<T>.
internal sealed partial class MotionStudio
{
    private const BindingFlags ApInst   = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private const BindingFlags ApStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private sealed class ApModel
    {
        public object  Model  = null!;   // ZModel
        public object? GoComp;           // ModelGoCompBase (declared type)
        public object? MgoRaw;           // ZModelGameObjectBase (declared type)
        public object? Ecs;              // MgoRaw cast to ECSZModelGameObject (ECS path), else null
        public object? GoMgo;            // MgoRaw cast to ZModelGameObject (GameObject path), else null
        public uint    Uid;              // ECSZModelGameObject.ECSUid (0 = not an ECS model)
    }

    private object? _apClone;   // ZModel from CloneModelForPhoto, kept until `unclone`

    // Player: ZEntityMgr.Instance.PlayerEnt.Model (same chain as HomeLayoutIo.TryGetPlayerPosition). Clone: _apClone.
    private ApModel? ApResolveModel(bool clone)
    {
        object? model;
        if (clone)
        {
            model = _apClone;
            if (model == null) { ApLine("no clone — run `clone` first"); return null; }
        }
        else
        {
            var ent = ApPlayerEntity();
            model = ent == null ? null : ApGet(ent, "Model");
            if (model == null) { ApLine("player entity/model not available (not in world?)"); return null; }
        }
        return ApModelOf(model);
    }

    // Any ZModel → its GoComp / ModelGameObject / ECS cast / ECSUid. Shared by ApResolveModel and the Motion Player's
    // stage copies (several photo copies at once — the probe's single _apClone can't name them).
    private static ApModel ApModelOf(object model)
    {
        var m = new ApModel { Model = model };
        m.GoComp = ApGet(model, "ModelGoComp");
        m.MgoRaw = m.GoComp == null ? null : ApGet(m.GoComp, "ModelGameObject");
        if (m.MgoRaw != null)
        {
            m.Ecs   = ApCastIfRuntime(m.MgoRaw, "Panda.ZGame.ECSZModelGameObject");
            m.GoMgo = m.Ecs == null ? ApCastIfRuntime(m.MgoRaw, "Panda.ZGame.ZModelGameObject") : null;
        }
        if (m.Ecs != null && ApGet(m.Ecs, "ECSUid") is uint u) m.Uid = u;
        return m;
    }

    private static object? ApPlayerEntity()
    {
        var mgrT = StellarInterop.FindType("Panda.ZGame.ZEntityMgr");
        if (mgrT == null) return null;
        const BindingFlags pubStatic = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        if (mgrT.GetProperty("IsCreated", pubStatic)?.GetValue(null) is false) return null;   // don't lazily create it
        var mgr = mgrT.GetProperty("Instance", pubStatic)?.GetValue(null);
        return mgr == null ? null : ApGet(mgr, "PlayerEnt");
    }

    // ZSingleton<T>.Instance lazily CREATES the singleton — check IsCreated first (Framework-Interop-Foundation.md §1).
    private static object? ApSingleton(string typeName)
    {
        var t = StellarInterop.FindType(typeName);
        if (t == null) return null;
        const BindingFlags pubStatic = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        if (t.GetProperty("IsCreated", pubStatic)?.GetValue(null) is false) return null;
        return t.GetProperty("Instance", pubStatic)?.GetValue(null);
    }

    // Property read walking the declared chain (DeclaredOnly per level → no AmbiguousMatch on Il2CppInterop's `new`
    // re-declarations of overridden properties). IL2CPP fields surface as properties too.
    private static object? ApGet(object o, string name)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var p = t.GetProperty(name, ApInst);
            if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(o);
        }
        return null;
    }

    // Instance method call by name + arity (first match up the chain). Cold paths only.
    private static object? ApCall(object o, string name, params object?[] args)
    {
        var mi = ApFindMethod(o.GetType(), name, args.Length, ApInst, null);
        if (mi == null) throw new MissingMethodException(o.GetType().FullName, name);
        return mi.Invoke(o, args);
    }

    // Name + arity hand-scan, optionally pinned by the first parameter's type name (overloads differ by type, not
    // count: SetLocalRotation(in Quaternion) vs (string, in Quaternion) — Framework-Interop-Foundation.md §1 keep-rule).
    private static MethodInfo? ApFindMethod(Type t, string name, int argc, BindingFlags flags, string? firstParamType)
    {
        for (Type? cur = t; cur != null; cur = cur.BaseType)
            foreach (var m in cur.GetMethods(flags | BindingFlags.DeclaredOnly))
            {
                if (m.Name != name) continue;
                var ps = m.GetParameters();
                if (ps.Length != argc) continue;
                if (firstParamType != null && (ps.Length == 0 || ApElem(ps[0].ParameterType).Name != firstParamType)) continue;
                return m;
            }
        return null;
    }

    // `in`/`ref` params arrive as ByRef types — the element is what we construct/compare.
    private static Type ApElem(Type t) => t.IsByRef ? t.GetElementType()! : t;

    // Cached: `bones` calls HasTransform ~700× and IsTransformParent n² in one command — don't rescan GetMethods each time.
    private static readonly System.Collections.Generic.Dictionary<string, MethodInfo> _apStaticMi = new();

    private static object? ApStaticCall(string typeName, string method, string? firstParamType, params object?[] args)
    {
        var key = $"{typeName}|{method}|{firstParamType}|{args.Length}";
        if (!_apStaticMi.TryGetValue(key, out var mi))
        {
            var t = StellarInterop.FindType(typeName) ?? throw new TypeLoadException(typeName);
            mi = ApFindMethod(t, method, args.Length, ApStatic, firstParamType) ?? throw new MissingMethodException(typeName, method);
            _apStaticMi[key] = mi;
        }
        return mi.Invoke(null, args);
    }

    private static MethodInfo? _apTryCast;

    // Cast to `typeName` only when the IL2CPP runtime object really is one (TryCast returns null otherwise).
    private static object? ApCastIfRuntime(object o, string typeName)
    {
        var t = StellarInterop.FindType(typeName);
        if (t == null) return null;
        if (t.IsInstanceOfType(o)) return o;
        try
        {
            if (_apTryCast == null)
            {
                var b = o.GetType();
                while (b != null && b.Name != "Il2CppObjectBase") b = b.BaseType;
                _apTryCast = b?.GetMethod("TryCast", BindingFlags.Public | BindingFlags.Instance);
            }
            return _apTryCast?.MakeGenericMethod(t).Invoke(o, null);
        }
        catch { return null; }
    }

    // Real IL2CPP class name (the managed wrapper type is only the declared type — see header).
    private static string ApRtType(object? o)
    {
        if (o == null) return "null";
        try { if (o is Il2CppSystem.Object io) return io.GetIl2CppType().FullName; } catch { }
        return o.GetType().FullName ?? "?";
    }

    // ── ECSModelResourceManager / FixedStringExtensions statics (dump.cs 1430022 / 1432133) ─────────────────────────
    private const string ApResMgr = "ECSModel.ECSModelResourceManager";

    private static bool? ApHasTransform(uint uid, string bone)
    {
        try { return ApStaticCall(ApResMgr, "HasTransform", "UInt32", uid, bone) as bool?; }
        catch { return null; }
    }

    // ECSModel.FixedStringExtensions.CalculateHash128(string) — the rig's name→Hash128 (RigBoneInfo.hash) function.
    private static object? ApBoneHash(string bone) =>
        ApStaticCall("ECSModel.FixedStringExtensions", "CalculateHash128", "String", bone);
}
