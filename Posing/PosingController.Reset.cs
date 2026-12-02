using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

// The PosingController reset / forget paths (split from PosingController.cs for the 500-line cap): Reset this person (pose
// only), Remove copy (ResetPerson), released people forgotten, the Reset scene / world-left forgets, the pose-file touch.
internal sealed partial class PosingController
{
    /// <summary>Reset this person (user decision 2026-12-02, "same rule" for every person): the POSE only — action,
    /// expression, head / eyes, facing and place back to normal — and the person STAYS in the scene. Remove copy
    /// (<see cref="ResetPerson"/> / the summon's send-away) is the other button.
    /// <para>fw 2.38 <c>IPoseTarget.ResetPose()</c> does it for everyone: it keeps a finished copy, NPC stand-in, summon or
    /// copy of you (the target stays Ready — the panel goes back to its defaults, UserPosed so the next poll does not re-show
    /// the hidden real person's running emote as the copy's), and falls back to the full reset where there is no finished
    /// copy to keep (you posed live, Loading / Failed / Full — still the way out of those): that target is forgotten, as
    /// <see cref="ResetPerson"/> does. Replaced the plugin-side keep-copy reset (control-by-control defaults +
    /// ZAnimActionPlayMgr.ResetAction on the copy, and re-opening a summon's target).</para></summary>
    public void ResetPose()
    {
        var key = Subject.Value;
        if (!_targets.TryGetValue(key, out var t)) { ResetPerson(); return; }
        t.ResetPose();
        if (t.State == PoseTargetState.Ready)
        {
            _states[key] = new PersonUiState { UserPosed = true };
            return;
        }
        _targets.Remove(key);
        _states.Remove(key);
        AnnouncePosed();
        // A summon not Ready yet took the full reset: open its target again — the camera finds a summon only through it.
        if (SummonIds.IsSummon(Subject)) TouchForFile();
    }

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
