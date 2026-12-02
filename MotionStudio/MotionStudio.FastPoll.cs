using System;

namespace Stellar.PhotoStudio;

// Motion Studio — FAST POLL of the add chain (speed-up, user-approved 2026-12-02). A monster add waits on its model, and a
// saved line-up's queue on its adds; each wait used to be checked by the 4 Hz engine poll, so every wait lost up to 250 ms
// on top of the real work. While a monster add or a saved line-up rebuild is in flight, the chain is checked from the
// shared per-rendered-frame hook (MotionStudio.FrameHook.cs) instead — RATE-LIMITED to 30 Hz, because the checks themselves
// allocate (ApGet / ApCall reflection on the model: boxed bools, params arrays). Clone player adds no longer need it: the
// framework's summon service polls its own build every framework tick and raises Ready (MotionStudio.Summon.cs); only a
// ready summon held by a loading stage is re-tried here. Per frame that costs one bool
// + one float compare; the 30 Hz pass only runs during the second or so of a user-started add (Plugin-Performance-Rules.md
// §7: ≤ 30 Hz, nothing while idle). Idle = the hook's flag is off again: zero cost.
// Timeouts are unchanged (they compare MpNow to the steps' deadlines, whatever polls them). If the frame hook can't be
// installed, the 4 Hz engine poll keeps running the chain exactly as before.
internal sealed partial class MotionStudio
{
    private const float MsFastEvery = 1f / 30f;

    private bool _msFastOn;      // the frame hook runs MsFastFrame (MpLateSync)
    private bool _msFastFailed;  // a fast pass threw: the 4 Hz poll only, until the plugin reloads (no 4 Hz warning loop)
    private float _msFastNext, _msFastLast;

    // The frame hook is actually running the chain. If it stops being called (a frame without CameraManager.LateUpdate,
    // e.g. a loading screen — unverified that it ever happens), the 4 Hz poll takes the chain back after 0.5 s, so an add
    // never stalls on a silent hook.
    private bool MsFastLive => _msFastOn && MpNow - _msFastLast < 0.5f;

    // Anything in the add chain that waits on the game. A restore past its last add (only re-placing copies that turn
    // ready) and a standing `mpmon` probe model don't need it.
    private bool MsFastWanted => MpMonBusy || _msRestore is { Done: false };

    // The add chain's checks, in dependency order (Clone player summons held by a loading stage → the monster job → the
    // line-up queue, which moves on their answers). Called by the frame hook (30 Hz) or the 4 Hz engine poll, never both.
    private void MsAddChainPoll()
    {
        if (_msSumAdds.Count > 0) MsSumTick();                                 // ready Clone player summons waiting to land (.Summon.cs)
        if (_mpMon != null) MpMonTick();                                       // monster add / mpmon model (.Monster.cs)
        if (_msRestore != null) MsRestoreTick();                               // saved line-up queue (.SongRestore.cs)
    }

    // Switch the per-frame check on / off. Cold: the 4 Hz engine poll, and right after an add starts (so its first wait
    // is already checked fast). MpLateInstallHook is a cached bool after its one install attempt.
    private void MsFastSync()
    {
        bool want = !_msFastFailed && MsFastWanted && MpLateInstallHook();
        if (want == _msFastOn) return;
        _msFastOn = want;
        _msFastNext = 0f;
        _msFastLast = MpNow;
        MpLateSync();
    }

    // Every rendered frame while _msFastOn (MpLateFrame). Runs inside a Harmony postfix on CameraManager.LateUpdate:
    // nothing may escape into the game's frame.
    private void MsFastFrame()
    {
        float now = MpNow;
        if (now < _msFastNext) return;
        _msFastNext = now + MsFastEvery;
        _msFastLast = now;
        try { MsAddChainPoll(); }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MpStage] fast add poll failed — back to the 4 Hz poll: {ApMsg(ex)}");
            _msFastOn = false;
            _msFastFailed = true;
            MpLateSync();
            return;
        }
        if (!MsFastWanted) { _msFastOn = false; MpLateSync(); }   // the add landed / failed: idle cost 0 again
    }
}
