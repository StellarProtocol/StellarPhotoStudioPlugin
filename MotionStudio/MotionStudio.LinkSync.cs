using System;
using System.Globalization;

namespace Stellar.PhotoStudio;

// Motion Studio LINK — what the room does to the dance (session: MotionStudio.Link.cs). Ported from the Experiment
// Motion Player (Plugin.MotionPlayer.LinkSync.cs, validated 11-27); every room action goes through the SAME transport paths
// the PLAY buttons use (MpPlayAll / MpStartGroup, MpFreezeAt, MpResume, MpStop), so live boxes, the authoritative Stop +
// verify-after-release, mouth bake, music and the MMD camera behave exactly as for a local play.
//
// Time mapping. The room says: song position x sounds at T + x on the game server clock (protocol §2 PlaySong; P = this
// play's start position, so the play starts sounding at T + P). The dance's shared clock t (seconds into the PART, the
// same clock as Play all — MotionStudio.Play.cs) follows
//        t = (serverNow − T − offset) / 1000        → it starts at the instant T + P + offset, at t = P.
// Start offset: + = the dance later than the room, − = earlier (−2000…+2000 ms, saved).
//
//   Room play, instant in the future  → Hide window applies, the countdown badge shows "<motion> · room start" (the
//       Count-in dropdown is NOT used), the clips convert NOW and wait (MpPumpLoad holds on _mlHold), and a per-frame check
//       (on the shared CameraManager.LateUpdate hook, only while a start is pending) releases the start on the exact frame
//       the instant passes — then MpStartGroup anchors t from the clock (MpLkAnchorStart), so a conversion that finishes
//       late joins at the right position instead of starting from the top.
//   Room play, instant already past   → late join / seek: start (or re-anchor) at once at t from the clock.
//   Same song, new T / P (seek, resume) with the room's dance on stage → freeze at P now, resume on the instant.
//   Room pause (stop paused:true)     → freeze at positionMs − offset. Room stop → dance stops, window comes back.
//   Song over (T + duration + 1.5 s, like Maestro) → the dance is NOT stopped (user 2026-11-27): it runs on to the end of
//       the motion (last pose / Loop), window stays hidden; a next room play restarts it, a room stop still stops it.
//   Play hotkey / Stop / Cancel / local Play all → this PC only: the play is latched so a re-sent `play` doesn't restart
//       it; the next room song (any new T / P) starts it again.
// While the room's dance plays, the 10 Hz tick re-anchors t when it drifts > 50 ms from the clock (frame clock vs server
// clock; a 5 s game clock resync steps it a little). A local Pause holds; Resume snaps back into the room's time (the same
// drift check); a local seek is pulled back the same way.
internal sealed partial class MotionStudio
{
    private const string MlOffsetCfgKey = "motionstudio_link_offset_ms";
    private const int    MlOffsetMax = 2000, MlOffsetStep = 10;
    private const float  MlDriftMax = 0.05f, MlJoinedShow = 3f;

    private sealed class MlSong
    {
        public string SongId = "", Title = "";
        public int DurationMs, P;
        public long T;
        public bool HasNext;
    }

    private MlSong? _mlSong;            // the room's running (or paused) song; null = room idle
    private string _mlKey = "";         // songId|T|P of _mlSong's play (a seek / resume = a new key)
    private string _mlStoppedKey = "";  // the play the user stopped on this PC (not restarted by a re-send)
    private bool _mlPaused;
    private int  _mlPausedPos;          // room song position (ms) of the pause
    private bool _mlHasNext;            // the room announced a next song (`next` / PlaySong.next)
    private int  _mlOffsetMs;

    private bool _mlDriving;            // the group on stage (or loading / held) was started by the room
    private bool _mlHold;               // MpPumpLoad holds the finished load until the start instant
    private bool _mlCount;              // _mpCountEnd currently mirrors the room count (badge); MpCountTick leaves it alone
    private int  _mlPend;               // 0 none · 1 fresh start · 2 resume the dance on stage (seek / resume)
    private long _mlInstant;            // server ms the pending start fires at (T + P + offset)
    private float _mlJoinedUntil;       // "Linked · joined at m:ss" shown until this MpNow
    private int  _mlJoinedAtMs;

    private bool _mlLateOn;             // the start-instant check rides the shared LateUpdate hook (MotionStudio.FrameHook.cs)
    private Action<float>? _mlFrameFn;  // fallback when that hook failed to install: IFramework.Update
    private bool _mlUpdOn;

    private static string MlKeyOf(MlSong s) =>
        s.SongId + "|" + s.T.ToString(CultureInfo.InvariantCulture) + "|" + s.P.ToString(CultureInfo.InvariantCulture);

    private float MlDanceSec(long now) => _mlSong == null ? 0f : MathF.Max(0f, (now - _mlSong.T - _mlOffsetMs) / 1000f);

    // t wrapped into the part (Loop) or held at its end, as MpSharedT would show it.
    private float MlWrap(float t)
    {
        float len = MpPartLen;
        if (len <= 0f) return 0f;
        return _mpLoop ? t % len : MathF.Min(t, len);
    }

    // Room song position for ClientStatus / the header: paused position; P before the start; else now − T.
    private int MlRoomPosMs()
    {
        var s = _mlSong;
        if (s == null) return 0;
        int dur = Math.Max(0, s.DurationMs);
        if (_mlPaused) return Math.Clamp(_mlPausedPos, 0, dur > 0 ? dur : int.MaxValue);
        long now = MlNow();
        if (now <= 0 || s.T <= 0) return s.P;
        long pos = Math.Max(now - s.T, s.P);
        return (int)Math.Clamp(pos, 0, dur > 0 ? dur : int.MaxValue);
    }

    private int MlStateCode()
    {
        if (_mlPend != 0) return 1;   // waiting for the instant (fresh start, or a seek / resume of the dance on stage)
        return _mlDriving && _mpState == MpState.Playing && _mlSong != null && !_mlPaused ? 2 : 0;
    }

    // ── room messages ─────────────────────────────────────────────────────────────────────────────────────────────
    private void MpLkOnPlay(MlSong s)
    {
        string key = MlKeyOf(s);
        _mlHasNext = s.HasNext;
        // The same play re-sent (reconnect / rejoin; protocol: idempotent): keep whatever we are doing with it.
        if (!_mlPaused && _mlSong != null && key == _mlKey
            && (key == _mlStoppedKey || (_mlDriving && (MpGroupActive || _mlPend != 0 || _mpState == MpState.Loading))))
        { _mlSong = s; return; }

        bool sameSong = _mlSong != null && _mlSong.SongId == s.SongId;
        _mlSong = s; _mlKey = key; _mlStoppedKey = ""; _mlPaused = false;
        _mlInstant = s.T + s.P + _mlOffsetMs;
        long now = MlNow();
        MpStageLog($"link: play {s.SongId} '{s.Title}' T={s.T} P={s.P} offset={_mlOffsetMs} in {(now > 0 ? _mlInstant - now : 0)} ms");

        // Seek / resume of the room's dance already on stage: jump to P now, run from the instant.
        if (sameSong && _mlDriving && MpGroupActive && _mlPend != 1)
        {
            if (now > 0 && now >= _mlInstant) { if (_mpState == MpState.Frozen) MpResume(); MpLkReanchor(); }
            else { MpFreezeAt(MlWrap(s.P / 1000f)); _mlPend = 2; MpLkFrameOn(); }
            MpStatusDirty();
            return;
        }
        MpLkFreshStart(now);
    }

    private void MpLkFreshStart(long now)
    {
        MpLkCancelPending();
        if (MpCounting) { _mpCountEnd = 0f; _mpCountResume = false; _mpBadge?.SetVisible(false); }   // a local count-in gives way
        if (_mpState == MpState.Loading) MpCancel();                         // … and so does a local load
        _msPoseAt = -1f;   // the room plays (never "posed from stopped")
        if (!MpCanPlay) { MpStageLog("link: room play, but nobody has a motion to dance"); _mlDriving = false; return; }
        _mlDriving = true;
        if (_mpHideWin) MpHideForPlay();
        bool late = now > 0 && now >= _mlInstant;
        _mlHold = !late;
        MpPlayAll();   // converts now; held (MpPumpLoad) until the instant, or started at once (late) — anchored either way
        if (_mpState == MpState.Idle || _mpErr.Length > 0)
        {
            _mlHold = false; _mlDriving = false;
            MpShowBack();
            return;
        }
        if (late) return;
        _mlPend = 1;
        _mlCount = true;
        _mpBadgeSub = MlBadgeText();
        _mpBadgeGen = _msLangGen;
        _mpCountEnd = MpNow + MathF.Max(0.001f, (_mlInstant - MlNow()) / 1000f);
        _mpBadge?.SetVisible(true);
        MpLkFrameOn();
        MpStatusDirty();
    }

    // "<first dancer's motion> · room start" (the countdown badge's sub-line while the room counts).
    private string MlBadgeText()
    {
        string name = MpFirstMotionName();
        return name.Length > 0 ? LF("ms.link.badge", name) : L("ms.link.badgeNoName");
    }

    // stop {scope:"room"}: with paused:true = pause (freeze at the paused position), else the room stopped.
    private void MpLkOnRoomStop(bool paused, int positionMs)
    {
        if (paused && _mlSong != null)
        {
            _mlPaused = true;
            _mlPausedPos = positionMs;
            if (_mlPend == 1) { MpLkCancelPending(); _mlDriving = false; }   // paused during the count: the resume starts it
            else _mlPend = 0;
            MpLkFrameOff();
            if (_mlDriving && MpGroupActive) MpFreezeAt(MlWrap(MathF.Max(0f, (positionMs - _mlOffsetMs) / 1000f)));
            MpStatusDirty();
            return;
        }
        MpLkResetSong();
        MpLkStopDance(showBack: true);
    }

    // welcome.paused (join / reconnect while the room is paused): remember the song, freeze a dance that is on stage.
    private void MpLkWelcomePaused(MlSong p, int positionMs)
    {
        if (_mlSong == null || _mlSong.SongId != p.SongId) { _mlSong = p; _mlKey = MlKeyOf(p); }
        MpLkOnRoomStop(true, positionMs);
    }

    private void MpLkResetSong()
    {
        _mlSong = null; _mlKey = ""; _mlPaused = false; _mlPausedPos = 0;
    }

    // Stop the ROOM's dance (never a local one) and cancel a pending start; showBack = the window we hid comes back.
    private void MpLkStopDance(bool showBack)
    {
        bool was = _mlDriving || _mlPend != 0;
        MpLkCancelPending();
        if (_mlDriving && MpGroupActive) MpStop();                        // the authoritative Stop (.Stop.cs)
        else if (_mlDriving && _mpState == MpState.Loading) MpCancel();   // a late join still converting
        _mlDriving = false;
        if (showBack && was) MpShowBack();
        MpStatusDirty();
    }

    // Play hotkey / Stop / Cancel / a local Play all: the room's dance ends on THIS PC; a re-sent play won't restart it.
    private void MpLkLocalStop()
    {
        if (!_mlDriving && _mlPend == 0) return;
        if (_mlKey.Length > 0) _mlStoppedKey = _mlKey;
        MpLkCancelPending();
        _mlDriving = false;
    }

    private void MpLkCancelPending()
    {
        bool fresh = _mlPend == 1 || _mlHold;
        _mlPend = 0;
        MpLkFrameOff();
        MpLkEndCount();
        _mlHold = false;
        if (fresh && _mpState == MpState.Loading) MpCancel();   // clips stay cached: the next start is instant
    }

    private void MpLkEndCount()
    {
        if (!_mlCount) return;
        _mlCount = false;
        _mpCountEnd = 0f;
        _mpBadge?.SetVisible(false);
        MpStatusDirty();
    }

    // ── start instant (per frame, only while a start is pending) ──────────────────────────────────────────────────
    // One clock read + a compare per rendered frame; the badge deadline follows the server clock (MpNow domain) so it
    // reads the room's count. Rides the shared CameraManager.LateUpdate postfix (MotionStudio.FrameHook.cs); if that hook
    // can't install, IFramework.Update instead (the plugin's tick rate — a few ms later at worst).
    private void MpLkFrameOn()
    {
        if (_mlLateOn || _mlUpdOn) return;
        if (MpLateInstallHook()) { _mlLateOn = true; MpLateSync(); return; }
        _mlFrameFn ??= _ => MpLkFrame();
        _services.Framework.Update += _mlFrameFn;
        _mlUpdOn = true;
    }

    private void MpLkFrameOff()
    {
        if (_mlLateOn) { _mlLateOn = false; MpLateSync(); }
        if (!_mlUpdOn) return;
        _mlUpdOn = false;
        try { _services.Framework.Update -= _mlFrameFn; } catch { }
    }

    private void MpLkFrame()
    {
        if (_mlPend == 0) { MpLkFrameOff(); return; }
        long now = MlNow();
        if (now <= 0) return;   // clock not synced yet: wait
        if (_mlCount) _mpCountEnd = MpNow + MathF.Max(0.001f, (_mlInstant - now) / 1000f);
        if (now < _mlInstant) return;
        int kind = _mlPend;
        _mlPend = 0;
        MpLkFrameOff();
        try
        {
            if (kind == 1)
            {
                MpLkEndCount();
                _mlHold = false;
                if (_mpState == MpState.Loading) MpPumpLoad();   // all in → MpStartGroup now; else it starts (anchored) when done
                if (_mpState == MpState.Idle || _mpErr.Length > 0) { _mlDriving = false; MpShowBack(); }
            }
            else if (_mlDriving && MpGroupActive)
            {
                if (_mpState == MpState.Frozen) MpResume();
                MpLkReanchor();
            }
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] link start: {ex.Message}"); }
        MpStatusDirty();
    }

    // MpStartGroup (right after _mpT0 = MpNow, playing — not posed): a room-started group takes its time from the clock.
    private void MpLkAnchorStart()
    {
        if (!_mlDriving || _mlSong == null || _mlPaused || _mpState != MpState.Playing) return;
        long now = MlNow();
        if (now <= 0) return;
        _mpT0 = MpNow - MlDanceSec(now);
        if (now - _mlInstant > 1000) { _mlJoinedAtMs = (int)Math.Max(0, now - _mlSong.T); _mlJoinedUntil = MpNow + MlJoinedShow; }
        MpStageLog($"link: dance starts at {MpTime(MlDanceSec(now))} ({now - _mlInstant} ms after the instant)");
    }

    // Jump the playing group onto the clock now (seek / resume / offset change): everyone re-posed on the next drive
    // frame, music re-seeks at once (as MsSeekTo, MotionStudio.Seek.cs).
    private void MpLkReanchor()
    {
        if (!_mlDriving || _mpState != MpState.Playing || _mlSong == null || _mlPaused) return;
        long now = MlNow();
        if (now <= 0) return;
        _mpT0 = MpNow - MlDanceSec(now);
        _mpFrameTouched = false;
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { } d) d.LastNorm = -1f;
        _mpMusGroup = -1;   // forces MpMusicSync to Seek
        MpMusicSync();
        MpDriveSync();
        MpStatusDirty();
    }

    // ── 10 Hz (MpLkTick, linked only) ─────────────────────────────────────────────────────────────────────────────
    private void MpLkSyncTick()
    {
        var s = _mlSong;
        if (s == null) return;
        long now = MlNow();
        if (now <= 0) return;
        if (!_mlPaused && s.DurationMs > 0 && s.T > 0 && now > s.T + s.DurationMs + 1500)
        {
            // User 2026-11-27 ("the dance gets cut off when the song ends"): the dance is NOT stopped — it runs on to the
            // end of the motion like a local dance (holds the last pose, or loops with Loop; the window stays hidden).
            // _mlDriving stays true, so a room `stop` still stops it and the next room `play` restarts it at its instant;
            // with _mlSong gone there is no more re-anchoring, the dance just runs on its own clock.
            MpStageLog($"link: song {s.SongId} over — the dance runs on to its end");
            if (_mlPend != 0) MpLkCancelPending();
            MpLkResetSong();
            MpStatusDirty();
            return;
        }
        if (!_mlDriving || _mpState != MpState.Playing || _mlPaused || _mlPend != 0) return;
        float len = MpPartLen;
        float err = MlDanceSec(now) - (MpNow - _mpT0);
        if (_mpLoop && len > 0f) { err %= len; if (err > len / 2f) err -= len; else if (err < -len / 2f) err += len; }
        if (MathF.Abs(err) > MlDriftMax) _mpT0 -= err;
    }

    // ── Start offset ──────────────────────────────────────────────────────────────────────────────────────────────
    private void MpLkSetOffset(int ms)
    {
        ms = Math.Clamp(ms, -MlOffsetMax, MlOffsetMax);
        if (ms == _mlOffsetMs) return;
        _mlOffsetMs = ms;
        _cfg.Set<int>(MlOffsetCfgKey, ms);
        _cfg.Save();
        var s = _mlSong;
        if (s == null) return;
        _mlInstant = s.T + s.P + ms;   // a pending start moves with it
        if (_mlPaused && _mlDriving && MpGroupActive) MpFreezeAt(MlWrap(MathF.Max(0f, (_mlPausedPos - ms) / 1000f)));
        else if (_mlPend == 2 && _mpState == MpState.Frozen) MpFreezeAt(MlWrap(s.P / 1000f));
        else MpLkReanchor();   // live while playing: the dance shifts at once
    }
}
