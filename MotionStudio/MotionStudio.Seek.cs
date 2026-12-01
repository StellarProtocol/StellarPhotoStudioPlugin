using System;
using Stellar.PhotoStudio.Songs;

namespace Stellar.PhotoStudio;

// Motion Studio — SEEK while playing (PLAY timeline, ‹ ›, the frame box). Before this the timeline only STORED a dragged
// value while playing (_mpFrameT / _mpFrameTouched — "Freeze here" used it) and the shown knob read that value, so the
// slider stayed where it was dropped while the clock, the dancers, the music and the camera carried on unchanged.
//
// Now: while the button is held the knob follows the hand (MpFrameGet shows _mpFrameT) and the clock keeps running
// untouched. SliderElement has no release callback (its Set fires every drag frame), so the 10 Hz tick watches the left
// button (UnityEngine.Input, read only while a drag is pending) and on release MsSeekTo re-anchors the ONE shared clock
// (_mpT0 = now − t; PlayClock.AnchorFor): every dancer (You, copies, Clone players, monsters — and their face / lip
// layers, sampled from the same absolute time) is posed there on the next drive frame, the MMD camera reads the clock per
// frame, and the music is told to re-seek now (+ its offset, in MpMusicSync). Part start / end and Loop hold because t is
// clamped to the part and the clock keeps wrapping / holding as before. Cloth sees the jump and resets itself (.Cloth.cs).
// Paused: the slider re-poses the held frame. Stopped: the drop poses everyone there, paused (MotionStudio.Pause.cs).
internal sealed partial class MotionStudio
{
    private bool _msSeekHeld;   // the timeline was dragged while playing; seek when the button is released

    // 10 Hz tick. One bool check unless a drag is pending.
    private void MsSeekTick()
    {
        if (!_msSeekHeld) return;
        bool idle = _mpState == MpState.Idle;
        if (_mpState != MpState.Playing && !idle) { _msSeekHeld = false; return; }   // paused / loading meanwhile
        bool down;
        try { down = UnityEngine.Input.GetMouseButton(0); } catch { down = false; }   // unreadable → treat as released
        if (down) return;
        if (!idle) { MsSeekTo(_mpFrameT, "timeline"); return; }
        _msSeekHeld = false;   // stopped: pose everyone there, paused (MotionStudio.Pause.cs)
        float t = _mpFrameT;
        _mpFrameTouched = false;
        MsPoseFromStopped(t);
    }

    // Everyone to shared time t (seconds into the part) and play on from there.
    private void MsSeekTo(float t, string why)
    {
        _msSeekHeld = false;
        _mpFrameTouched = false;
        if (_mpState != MpState.Playing) return;
        t = MpSnapT(Math.Clamp(t, 0f, MpPartLen));
        _mpT0 = PlayClock.AnchorFor(MpNow, t);
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { } d) d.LastNorm = -1f;   // next drive frame re-poses all
        _mpMusGroup = -1;    // music: forces a re-seek to the new time (+ offset) right now, not at the next drift check
        MpMusicSync();
        MpDriveSync();
        MpStageLog($"seek ({why}): {MpTime(t)} into the part — dancers, music and camera follow");
        MpStatusDirty();
    }
}
