using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

// The PosingController reset / forget paths (split from PosingController.cs for the 500-line cap): Reset this person (pose
// only), Remove copy (ResetPerson), released people forgotten, the Reset scene / world-left forgets, the pose-file touch.
internal sealed partial class PosingController
{
    /// <summary>Reset this person (user decision 2026-12-02, "same rule" for a nearby copy and a summon): the POSE only —
    /// action, expression, head / eyes and facing back to normal — and the person STAYS in the scene. Remove copy
    /// (<see cref="ResetPerson"/> / the summon's send-away) is the other button.
    /// <para>You and a summon: the framework's <c>IPoseTarget.Reset()</c> already undoes only what was touched and keeps the
    /// model (fw SelfPoseModel / SummonPoseModel.Close); a summon's target is opened again at once, since the camera finds a
    /// summon only through it (<see cref="Select(EntityId)"/>).</para>
    /// <para>A nearby player / NPC: the framework's <c>Reset()</c> REMOVES the copy (ClonePoseModel) and fw 2.38
    /// <c>IPoseTarget</c> has no keep-copy reset, so each control is set back to its default on the live target here; the
    /// game action is stopped by <paramref name="stopCopyAction"/> (the plugin's ZAnimActionPlayMgr.ResetAction(model) —
    /// the call the framework's own copy close makes). A detected action (the person's own, only held) is just let go
    /// (Moment −1), as the framework does. A target that is not Ready (Loading / Failed / Full) has no finished copy to
    /// keep: the full reset, which stays the way out of Failed / a stuck Loading.</para></summary>
    public void ResetPose(Action<EntityId, IPoseTarget> stopCopyAction)
    {
        var id = Subject;
        bool summon = SummonIds.IsSummon(id);
        if (SubjectIsSelf || summon || !_targets.TryGetValue(id.Value, out var t) || t.State != PoseTargetState.Ready)
        {
            ResetPerson();
            if (summon) TouchForFile();
            return;
        }
        var s = State;
        if (s.Action is not null)
        {
            t.Moment = -1f;
            if (!s.Detected) stopCopyAction(id, t);
        }
        t.SetExpression(0, false);
        t.Aim(LookPart.Head, 0f, 0f);
        t.Aim(LookPart.Eyes, 0f, 0f);
        t.SetLook(LookPart.Head, LookMode.Default, false);
        t.SetLook(LookPart.Eyes, LookMode.Default, false);
        t.Yaw = 0f;
        // The panel back to its defaults. UserPosed: the copy now stands still — don't let the next poll re-show the real
        // (hidden) person's running emote as this copy's pose.
        _states[id.Value] = new PersonUiState { UserPosed = true };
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
