using System;
using System.Reflection;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

/// <summary>
/// The game model a posed person is SEEN as — the framework's photo copy of another player — for laying a pose file's clip
/// on it (Plugin.MmdPose.cs). Two routes, chosen once:
/// <list type="bullet">
/// <item>fw ≥ 2.38.0: the public <c>IPosedModels.PosedModel(EntityId)</c> (a base of IPosing). The plugin still builds
/// against the 2.37 Stellar.Abstractions package and must keep loading on 2.37, so the member is found by REFLECTION on the
/// loaded Abstractions and bound ONCE into a <c>Func&lt;EntityId, object?&gt;</c> on the plugin's IPosing (no compile-time
/// reference; same adoption pattern as MotionStudio.LiveBox.cs). Per call: one delegate invoke, no reflection.</item>
/// <item>Older frameworks (or the member missing): the framework's private objects by reflection — the target's private
/// <c>_model</c> (a SettledPoseModel around the ClonePoseModel) → its public <c>VisibleModel</c> (the copy's ZModel while it
/// lives, else null) — StellarResonanceModSystem Stellar.Application/Services/PoseTarget.cs + Infrastructure/Game/Posing
/// (fw 2.36/2.37). Member lookups cached per runtime type. A framework that renames them makes this return null (logged
/// once): the pick then times out with the panel's "couldn't load" toast — nothing else depends on it.</item>
/// </list>
/// Cold (polled at 10 Hz only while a pick waits for its copy). Which route is used is logged once.
/// </summary>
internal static class PoseTargetModel
{
    private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string PosedModelsType = "Stellar.Abstractions.Services.IPosedModels";

    private static int _routeState;                       // 0 = unresolved, 1 = public API, -1 = private reflection
    private static IPosing? _boundTo;                     // the IPosing the delegate is bound to (re-bound if it changes)
    private static Func<EntityId, object?>? _publicApi;

    private static Type? _targetType, _modelType;
    private static FieldInfo? _modelField;
    private static PropertyInfo? _visible;
    private static bool _warned;

    /// <param name="posing">The plugin's posing service (the public route's receiver; null = fallback only).</param>
    /// <param name="person">The posed person.</param>
    /// <param name="target">Their pose target (the fallback route reads its private model).</param>
    /// <param name="info">Info sink (the once-only route line).</param>
    /// <param name="warn">Warning sink.</param>
    public static object? Of(IPosing? posing, EntityId person, IPoseTarget target, Action<string> info, Action<string>? warn = null)
    {
        if (Route(posing, info, warn) > 0)
        {
            try { return _publicApi!(person); }
            catch (Exception ex) { return Missing(warn, "IPosing.PosedModel threw " + ex.GetType().Name + ": " + ex.Message); }
        }
        return ViaPrivateFields(target, warn);
    }

    // Resolved on the first call (and again only if the plugin's IPosing instance ever changes — it doesn't today).
    private static int Route(IPosing? posing, Action<string> info, Action<string>? warn)
    {
        if (_routeState != 0 && ReferenceEquals(posing, _boundTo)) return _routeState;
        var first = _routeState == 0;
        _boundTo = posing;
        _publicApi = null;
        _routeState = -1;
        string why;
        try { why = TryBind(posing); }
        catch (Exception ex) { why = ex.GetType().Name + ": " + ex.Message; }
        if (_publicApi != null) _routeState = 1;
        if (first)
        {
            if (_routeState > 0) info("[PhotoStudio] pose target model: public API (fw " + MotionStudio.MsFwRaw + ")");
            else info("[PhotoStudio] pose target model: fallback (private reflection) — " + why);
        }
        return _routeState;
    }

    // Null = bound (_publicApi set); else why not.
    private static string TryBind(IPosing? posing)
    {
        if (posing is null) return "no posing service";
        if (!MotionStudio.MsFwAtLeast(2, 38)) return "framework " + MotionStudio.MsFwRaw + " < 2.38.0";
        var t = typeof(IPosing).Assembly.GetType(PosedModelsType, throwOnError: false);
        var m = t?.GetMethod("PosedModel", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(EntityId) }, null);
        if (t is null || m is null || m.ReturnType != typeof(object) || !t.IsInstanceOfType(posing))
            return PosedModelsType + ".PosedModel(EntityId) not found on framework " + MotionStudio.MsFwRaw;
        // Bound to the instance: interface dispatch happens inside the delegate, no MethodInfo.Invoke per call.
        _publicApi = (Func<EntityId, object?>)Delegate.CreateDelegate(typeof(Func<EntityId, object?>), posing, m);
        return "";
    }

    private static object? ViaPrivateFields(IPoseTarget target, Action<string>? warn)
    {
        try
        {
            var tt = target.GetType();
            if (tt != _targetType) { _targetType = tt; _modelField = tt.GetField("_model", Inst); }
            if (_modelField is null) return Missing(warn, tt.FullName + "._model");
            if (_modelField.GetValue(target) is not { } model) return null;   // not made yet / closed
            var mt = model.GetType();
            if (mt != _modelType) { _modelType = mt; _visible = mt.GetProperty("VisibleModel", Inst); }
            if (_visible is null) return Missing(warn, mt.FullName + ".VisibleModel");
            return _visible.GetValue(model);
        }
        catch (Exception ex)
        {
            return Missing(warn, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static object? Missing(Action<string>? warn, string what)
    {
        if (!_warned) { _warned = true; warn?.Invoke("[PhotoStudio] pose files: can't reach the posed copy's model (" + what + ") — framework changed?"); }
        return null;
    }
}
