using System;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

/// <summary>
/// The game model a posed person is SEEN as — the framework's photo copy of another player — for laying a pose file's clip
/// on it (Plugin.MmdPose.cs). The framework's posing API has no model accessor (IPoseTarget: actions, Moment, expression,
/// look, facing), so this reads it from the framework's own objects by reflection: the target's private <c>_model</c>
/// (a SettledPoseModel around the ClonePoseModel) → its public <c>VisibleModel</c> (the copy's ZModel while it lives, else
/// null) — StellarResonanceModSystem Stellar.Application/Services/PoseTarget.cs + Infrastructure/Game/Posing (fw 2.36/2.37).
/// Cold (once per pick); member lookups cached per runtime type. A framework that renames them makes this return null
/// (logged once): the pick then times out with the panel's "couldn't load" toast — nothing else depends on it.
/// ⚠️ Framework-internal: a public accessor (e.g. IPosing.TryGetPosedModel) would be the clean route.
/// </summary>
internal static class PoseTargetModel
{
    private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static Type? _targetType, _modelType;
    private static FieldInfo? _modelField;
    private static PropertyInfo? _visible;
    private static bool _warned;

    public static object? Of(IPoseTarget target, Action<string>? warn = null)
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
