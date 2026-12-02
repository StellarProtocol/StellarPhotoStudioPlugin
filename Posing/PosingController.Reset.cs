using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

// The PosingController reset / forget paths (split from PosingController.cs for the 500-line cap): Reset this person,
// released people forgotten, the Reset scene / world-left forgets, and the pose-file touch.
internal sealed partial class PosingController
{
    /// <summary>Returns the subject to normal and forgets them — including from a <see cref="PoseTargetState.Failed"/> or
    /// stuck <see cref="PoseTargetState.Loading"/> state, the only way out of either (the framework holds Failed until
    /// <c>Reset()</c>). The next control re-selects fresh, so a Loading target's pending callback (already cancelled by
    /// the framework's own generation check) never lands on a reused object.</summary>
    public void ResetPerson()
    {
        var key = Subject.Value;
        if (_targets.TryGetValue(key, out var t)) t.Reset();
        _targets.Remove(key);
        _states.Remove(key);
        AnnouncePosed();
    }

    /// <summary>From <see cref="IPosing.Changed"/>: people the framework released (left, the scene ended, or the scene was
    /// reset) are forgotten; the next control selects them again. A model that finished loading or failed changes the
    /// count too.</summary>
    public void OnPosingChanged()
    {
        _releasedScratch.Clear();
        foreach (var kv in _targets)
            if (kv.Value.State == PoseTargetState.Released) _releasedScratch.Add(kv.Key);
        foreach (var key in _releasedScratch)
        {
            _targets.Remove(key);
            _states.Remove(key);
        }
        AnnouncePosed();
    }

    /// <summary>The Reset scene button (before <see cref="IPosing.ResetAll"/>): forgets every person's pose and panel state;
    /// the selection stays.</summary>
    public void ForgetPoses()
    {
        _targets.Clear();
        _states.Clear();
        LastResult = PoseResult.Applied;
        AnnouncePosed();
    }

    /// <summary>Forgets everything, the selection too (the world was left: entity ids no longer mean anyone).</summary>
    public void Clear()
    {
        ForgetPoses();
        _known.Clear();
        Subject = EntityId.None;
    }

    /// <summary>POSE panel "MMD files": the selected person's target, its copy / model made now if needed — the framework
    /// makes it on the first control that changes something, so the current facing is written back (no visible change).
    /// The plugin then lays the pose file on the model once the target is Ready. Null when posing is unavailable.</summary>
    public IPoseTarget? TouchForFile()
    {
        if (Target() is not { } t) return null;
        t.Yaw = State.Yaw;
        return t;
    }
}
