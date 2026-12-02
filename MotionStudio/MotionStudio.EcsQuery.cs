using System;
using System.Collections.Generic;
using System.Reflection;
using Stellar.Abstractions.Services;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

namespace Stellar.PhotoStudio;

// Motion Studio — READ-ONLY ECS entity queries for the raw chunk walk (MotionStudio.EcsRaw.cs, used by the cloth
// colliders + culling bounds). Kept from the Experiment plugin's MotionStudio.ClothDump.cs; its `mpcloth dump`
// counts / DynamicboneSystem readout were research probes and were not ported.
//   World.DefaultGameObjectInjectionWorld.EntityManager.CreateEntityQuery(ComponentType[]), all non-generic. The
//   ComponentType is built by hand (its typed ctor is stripped): TypeManager.GetTypeIndex(Il2CppSystem.Type) +
//   AccessModeType = ReadOnly (1). Queries are cached per World pointer and never disposed (the EntityManager owns them;
//   a few leak across a world).
internal sealed partial class MotionStudio
{
    private sealed class MpEcsQuery { public object? Query; public MethodInfo? Count, CountAll; public bool Enableable; public string Err = ""; }

    private readonly Dictionary<string, MpEcsQuery> _mpEcsQueries = new();
    private IntPtr _mpEcsWorldPtr;

    private object? MpEcsWorld(out Type? worldType)
    {
        worldType = StellarInterop.FindType("Unity.Entities.World");
        return worldType?.GetProperty("DefaultGameObjectInjectionWorld", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            ?.GetValue(null);
    }

    private MpEcsQuery MpEcsQueryFor(string typeName)
    {
        var world = MpEcsWorld(out var worldType);
        if (world == null) return new MpEcsQuery { Err = "no default World" };
        var wp = world is Il2CppObjectBase b ? b.Pointer : IntPtr.Zero;
        if (wp != _mpEcsWorldPtr) { _mpEcsQueries.Clear(); _mpEcsWorldPtr = wp; }   // new world → old queries are gone with it
        if (_mpEcsQueries.TryGetValue(typeName, out var cached)) return cached;
        var q = new MpEcsQuery();
        _mpEcsQueries[typeName] = q;
        try { MpEcsBuildQuery(world, worldType!, typeName, q); }
        catch (Exception ex) { q.Query = null; q.Err = ApMsg(ex); }
        return q;
    }

    private static void MpEcsBuildQuery(object world, Type worldType, string typeName, MpEcsQuery q)
    {
        var compT = StellarInterop.FindType(typeName) ?? throw new TypeLoadException(typeName);
        var tmT = StellarInterop.FindType("Unity.Entities.TypeManager") ?? throw new TypeLoadException("TypeManager");
        var ctT = StellarInterop.FindType("Unity.Entities.ComponentType") ?? throw new TypeLoadException("ComponentType");
        var getIdx = ApFindMethod(tmT, "GetTypeIndex", 1, ApStatic, "Type") ?? throw new MissingMethodException("TypeManager", "GetTypeIndex(Type)");
        var typeIndex = getIdx.Invoke(null, new object[] { Il2CppType.From(compT) });

        // ComponentType { TypeIndex, AccessModeType } built by hand (blittable struct → real fields; else interop properties).
        var ct = Activator.CreateInstance(ctT)!;
        MpSetMember(ct, "TypeIndex", _ => typeIndex);
        MpSetMember(ct, "AccessModeType", t => Enum.ToObject(t, 1));   // AccessMode.ReadOnly
        try { q.Enableable = ctT.GetProperty("IsEnableable")?.GetValue(ct) is true; } catch { }

        var em = worldType.GetProperty("EntityManager", BindingFlags.Public | BindingFlags.Instance)?.GetValue(world)
                 ?? throw new MissingMemberException("World", "EntityManager");
        MethodInfo? create = null;
        Type? arrT = null;
        foreach (var m in em.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name != "CreateEntityQuery" || m.IsGenericMethodDefinition) continue;
            var ps = m.GetParameters();
            if (ps.Length != 1) continue;
            var pt = ps[0].ParameterType;
            bool match = pt.IsArray ? pt.GetElementType() == ctT
                       : pt.IsGenericType && pt.GetGenericArguments() is { Length: 1 } ga && ga[0] == ctT;
            if (match) { create = m; arrT = pt; break; }
        }
        if (create == null) throw new MissingMethodException("EntityManager", "CreateEntityQuery(ComponentType[])");
        object arr;
        if (arrT!.IsArray) { var ma = Array.CreateInstance(ctT, 1); ma.SetValue(ct, 0); arr = ma; }
        else
        {
            arr = Activator.CreateInstance(arrT, new object[] { 1L })!;   // Il2CppStructArray<T>(long) / Il2CppReferenceArray<T>(long)
            arrT.GetProperty("Item")!.SetValue(arr, ct, new object[] { 0 });
        }
        q.Query = create.Invoke(em, new[] { arr }) ?? throw new InvalidOperationException("CreateEntityQuery returned null");
        var qt = q.Query.GetType();
        q.Count = qt.GetMethod("CalculateEntityCount", Type.EmptyTypes) ?? throw new MissingMethodException("EntityQuery", "CalculateEntityCount");
        q.CountAll = qt.GetMethod("CalculateEntityCountWithoutFiltering", Type.EmptyTypes) ?? q.Count;
    }

    // Field first (blittable Il2CppInterop struct; SetValue on the box mutates it), else a property.
    private static void MpSetMember(object box, string name, Func<Type, object?> value)
    {
        var t = box.GetType();
        var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) { f.SetValue(box, value(f.FieldType)); return; }
        var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMemberException(t.FullName, name);
        p.SetValue(box, value(p.PropertyType));
    }

    private static unsafe IntPtr MpToIntPtr(object? o) => o switch
    {
        null => IntPtr.Zero,
        IntPtr ip => ip,
        Pointer bp => (IntPtr)Pointer.Unbox(bp),
        _ => IntPtr.Zero,
    };
}
