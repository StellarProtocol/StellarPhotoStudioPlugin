using System;
using System.Reflection;
using UnityEngine;

namespace Stellar.PhotoStudio;

// POSE panel "MMD files" — laying, scrubbing, playing and releasing a pose file's clip on a person (MotionStudio.Pose.cs has
// the queue / cache). Same body route as the Motion Studio dancers (ECS-Animation-Rukhanka.md):
//   • layer 0, speed 0, normTime = the Moment; never StopAnimatorLayer(…, 0) — the (uid, 0) entry ApClipPlayOn records is
//     dropped right after the lay, so freeing a cached clip later can never empty a body's base layer;
//   • before the first lay the game's action is cleared (SetActionPersistTime −1 + ResetAction noExit) — the emote channel
//     is left alone: it carries the Expression the panel keeps on top (MpClearGameAction would reset it);
//   • the hand-back (MpResetModel: ResetAction + PlayCurrentState, and for a copy the held base idle of its body) is then
//     READ BACK now and ≥ 0.3 s later (MpStopVerify, the dancer flagged PoseFile so the off-stage verify still runs);
//   • an animated pose that plays is scrubbed once per rendered frame from the shared CameraManager.LateUpdate postfix
//     (MotionStudio.FrameHook.cs; framework Update fallback when the hook isn't there), only while one plays.
// You walking away (> 0.25 m, the Motion Studio rule) lets your pose go without a reset — the game already drives
// locomotion — and Motion Studio laying its dance on you takes over (PsYieldYou): both raise PoseEnded.
internal sealed partial class MotionStudio
{
    private bool _psDriving, _psLateOn;
    private Action<float>? _psUpdFn;
    private float _psLastNow = -1f, _psFrameDt = 1f / 60f;
    private int _psLateFrame = -10;
    private MethodInfo? _psPersistMi, _psResetNoExitMi;
    // You: walk-away watch (Motion Studio's MpBindPos pattern, a compiled Position getter — no reflection per poll).
    private object? _psPosComp;
    private Func<object, Vector3>? _psPosGet;
    private Type? _psPosType;
    private Vector3 _psPos0;

    // Model ready + uid. You: your live model. A copy: mesh in + Hip_J answers (MpTargetReady) — the framework says Ready
    // once the copy exists, its mesh may still stream in. false = not yet (or failed → removed).
    private bool PsResolveUid(PsPose p)
    {
        var d = p.D;
        if (d.Uid != 0 && (d.IsYou || d.Ready)) return true;   // resolved earlier (no reflection while it waits for a clip)
        try
        {
            if (d.IsYou)
            {
                var m = ApPlayerEntity() == null ? null : ApResolveModel(clone: false);
                d.Uid = m?.Uid ?? 0;
                if (d.Uid != 0 && _psPosComp == null) PsBindPos(m!);
                return d.Uid != 0;
            }
            if (d.Model == null) { PsFail(p, "no model"); return false; }
            d.Ready = MpTargetReady(ApModelOf(d.Model), d);
            return d.Ready;
        }
        catch (Exception ex) { PsFail(p, "model read threw " + ApMsg(ex)); return false; }
    }

    private void PsLay(PsPose p)
    {
        var d = p.D;
        var c = p.Clip!.Clip;
        float norm = p.Moment;
        if (!d.Laid)
        {
            PsClearAction(d);
            if (!MpPlayOn(c, d.Uid, 0, MpEnterFade, 0f, norm, quiet: false, setLayer: true)) { PsFail(p, "PlayClip unavailable"); return; }
            d.Laid = true;
            if (d.IsYou) PsRebasePos();
        }
        else if (!MpScrub(c, d.Uid, 0, MpEnterFade, norm)) { PsFail(p, "PlayClip failed"); return; }
        _apLayerClip.Remove((d.Uid, 0));   // never let a clip free stop a base layer (header)
        d.LastNorm = norm;
        p.State = PoseState.Ready;
        MpStageLog($"pose: {d.Label} uid={d.Uid} wears {c.Name} at norm {norm:0.###}{(p.Playing ? ", playing" : "")}");
        PsDriveSync();
    }

    // The photo UI's own reset, minus ResetEmote (MotionStudio.ActionClear.cs explains the sequence). Cold.
    private void PsClearAction(MpDancer d)
    {
        object? model;
        try { model = d.IsYou ? (ApPlayerEntity() is { } ent ? ApGet(ent, "Model") : null) : d.Model; }
        catch { model = null; }
        var mgr = model == null ? null : ApSingleton(ApAnimMgr);
        if (model == null || mgr == null) { MpStageLog($"pose: clear action {d.Label}: no model / manager"); return; }
        var t = mgr.GetType();
        string r = MpActCall(ref _psPersistMi, t, mgr, "SetActionPersistTime", 2, model, -1f, " persist")
                 + MpActCall(ref _psResetNoExitMi, t, mgr, "ResetAction", 2, model, true, " action");
        MpStageLog($"pose: clear action {d.Label}:{r}");
    }

    // Speed-0 re-pose at the Moment, only when it changed.
    private void PsScrub(PsPose p, float fade)
    {
        if (p.State != PoseState.Ready || p.Clip == null || !p.D.Laid) return;
        float norm = p.Moment;
        if (norm == p.D.LastNorm) return;
        if (MpScrub(p.Clip.Clip, p.D.Uid, 0, fade, norm)) p.D.LastNorm = norm;
    }

    // Removes p. reset = the hand-back to idle (only when a clip was laid and the model still exists); verify = its L0
    // read-back now + ≥ 0.3 s later (MpStopVerify). verify without reset (a game pose follows): the first read never
    // restores (idleSent: true), the delayed one restores idle only if our clip is still on layer 0.
    private void PsLetGo(PsPose p, bool reset, string why, bool verify = false)
    {
        _psPoses.Remove(p.Key);
        var d = p.D;
        string r = "nothing laid";
        if (d.Laid && d.Uid != 0)
        {
            _apLayerClip.Remove((d.Uid, 0));
            _mpIdleSent = !reset;
            if (reset) { try { r = MpResetModel(d); } catch (Exception ex) { r = "reset threw " + ApMsg(ex); } }
            else r = "no reset";
            d.Laid = false;   // the verify's "+0.3 s" read skips a dancer laid again meanwhile
            if (reset || verify)
            {
                try { MpStopVerify(d, _mpIdleSent); } catch (Exception ex) { MpStageLog($"pose verify threw {ApMsg(ex)}"); }
            }
        }
        d.Laid = false;
        d.LastNorm = -1f;
        p.Clip = null;
        if (d.IsYou) _psPosComp = null;
        MpStageLog($"pose: {d.Label} let go ({why}) — {r}");
        _psAny = _psPoses.Count > 0;
        PsDriveSync();
    }

    // A pose file is laid on this uid now (the delayed release verify must not "restore idle" over a newer pose).
    private bool PsWearsUid(uint uid)
    {
        if (uid == 0 || _psPoses.Count == 0) return false;
        foreach (var p in _psPoses.Values) if (p.D.Laid && p.D.Uid == uid) return true;
        return false;
    }

    // Motion Studio is about to lay its dance on YOU (MpPushDancer): its clip replaces ours on L0 — drop our record without
    // a hand-back (that would reset the dance) and tell the panel.
    private void PsYieldYou()
    {
        foreach (var p in _psPoses.Values)
        {
            if (!p.D.IsYou) continue;
            PsLetGo(p, reset: false, "Motion Studio dances on you");
            PoseEnded?.Invoke(p.Key, false);
            return;
        }
    }

    private void PsWatchYou()
    {
        foreach (var p in _psPoses.Values)
        {
            if (!p.D.IsYou || !p.D.Laid || !PsYouMoved()) continue;
            PsLetGo(p, reset: false, "you walked away");   // the game's locomotion carries on
            PoseEnded?.Invoke(p.Key, false);
            return;
        }
    }

    private void PsBindPos(ApModel m)
    {
        _psPosComp = m.GoComp;
        if (_psPosComp == null) return;
        var t = _psPosComp.GetType();
        if (t != _psPosType) { _psPosType = t; _psPosGet = MpBindVec3(t, "Position"); }
        if (_psPosGet == null) _psPosComp = null;
        else PsRebasePos();
    }

    private void PsRebasePos()
    {
        if (_psPosComp == null || _psPosGet == null) return;
        try { _psPos0 = _psPosGet(_psPosComp); } catch { _psPosComp = null; }
    }

    private bool PsYouMoved()
    {
        if (_psPosComp == null || _psPosGet == null) return false;
        Vector3 v;
        try { v = _psPosGet(_psPosComp); } catch { return true; }   // model replaced (teleport): the layer went with it
        float dx = v.x - _psPos0.x, dz = v.z - _psPos0.z;
        return dx * dx + dz * dz > MpMoveCancel * MpMoveCancel;
    }

    // ── play (animated poses) ─────────────────────────────────────────────────────────────────────────────────────
    private bool PsDriveWanted()
    {
        foreach (var p in _psPoses.Values) if (p.Playing && p.State == PoseState.Ready) return true;
        return false;
    }

    private void PsDriveSync()
    {
        bool want = PsDriveWanted();
        if (want == _psDriving) return;
        _psDriving = want;
        if (want)
        {
            _psLastNow = -1f;
            _psLateFrame = Time.frameCount;
            if (MpLateInstallHook()) { _psLateOn = true; MpLateSync(); }
            _psUpdFn ??= PsUpdate;
            _services.Framework.Update += _psUpdFn;   // fallback / backstop when the postfix doesn't fire
            return;
        }
        _psLateOn = false;
        MpLateSync();
        try { if (_psUpdFn != null) _services.Framework.Update -= _psUpdFn; } catch { }
    }

    private void PsUpdate(float dt)
    {
        if (!_psLateOn || Time.frameCount - _psLateFrame > 2) PsDrive(1f / 30f);
    }

    // Shared CameraManager.LateUpdate postfix → once per rendered frame while a pose plays (hot, 0 B).
    private void PsFrame()
    {
        int f = Time.frameCount;
        if (f == _psLateFrame) return;
        _psLateFrame = f;
        PsDrive(Math.Clamp(_psFrameDt * MpFrameFadeK, MpFrameFadeMin, MpFrameFadeMax));
    }

    private void PsDrive(float fade)
    {
        float now = MpNow, dt = _psLastNow < 0f ? 0f : now - _psLastNow;
        _psLastNow = now;
        if (dt > 0f && dt < 0.25f) _psFrameDt += (dt - _psFrameDt) * 0.1f;
        if (dt > 0.25f) dt = 0.25f;   // a hitch doesn't jump the pose
        bool frozen = PoseFrozen?.Invoke() == true;
        foreach (var p in _psPoses.Values)
        {
            if (!p.Playing || p.State != PoseState.Ready) continue;
            if (!frozen) p.Moment = Posing.PoseFrames.Advance(p.Moment, dt, p.Frames);
            PsScrub(p, fade);
        }
    }
}
