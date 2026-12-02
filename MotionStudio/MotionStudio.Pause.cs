using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — PLAY / PAUSE (approved 2026-12-02, "Play all becomes Play / Pause"; it replaced "Freeze here").
// The primary PLAY pill is one toggle whose label follows the state (fixed 272 px cell, so it never moves):
//   a  stopped              ▶ Play all        (count-in → Play all)
//   b  playing              ⏸ Pause           → everyone holds: every dancer incl. face / lip, the music and the camera
//                                               stop at the same moment (MpFreezeAt — the old Freeze, state Frozen)
//   c  paused (from b)      ▶ Resume          → all of them continue together from the paused time, NO count-in
//   d  posed from stopped   ▶ Play from here  → count-in, then Resume from the posed time
// (d) = from STOPPED, dragging the timeline (released) or typing a frame prepares everyone (the normal Play all load) and
// poses them PAUSED at that time (MpStartGroup takes _msPoseAt), with a green "✓ Posed at frame N" in the frame row for ~3 s.
// While paused, ‹ › step one frame and a typed frame / the slider re-pose everyone (MotionStudio.FrameRow.cs, .Play.cs).
// The PLAY caption hint reads "paused · everyone holds the pose" while paused (c and d).
// The pause sign is Photo Studio's existing pre-drawn white pause.png per pixel size (the Pose panel's, hinted per size by
// tools/icons/gen-studio-icons.py, 12–32 px like play.png) — the game font has no "⏸".
internal sealed partial class MotionStudio
{
    private bool _msPosed;               // the paused group was posed from stopped → the pill reads "Play from here"
    private float _msPoseAt = -1f;       // pose time (s into the part) the next group start should pause at; < 0 = none
    private bool _mpCountResume;         // the running count-in ends in a Resume (Play from here), not a Play all
    private float _msPosedAt = -100f;    // "✓ Posed at frame N" flash start
    private int _msPosedFrame, _msPosedGen = int.MinValue, _msPosedKey = int.MinValue;
    private string _msPosedText = "";

    private bool MsCanPose => _mpState == MpState.Idle && !MpCounting && MpCanPlay;
    private bool MsPrimaryEnabled => !MpCounting && (MpGroupActive || MpCanPlay);

    private string MsPrimaryLabel() => _mpState switch
    {
        MpState.Playing => L("ms.play.pause"),
        MpState.Frozen  => L(_msPosed ? "ms.play.fromHere" : "ms.play.resume"),
        _               => L("ms.play.playAll"),
    };

    // The primary pill (and the pause hotkey while a group is on stage).
    private void MsPrimaryClick()
    {
        if (MpCounting) return;
        switch (_mpState)
        {
            case MpState.Playing: MsPause(); break;
            case MpState.Frozen:
                if (_msPosed) MsPlayFromHere(); else MpResume();
                break;
            case MpState.Idle: MpPlayAllStart(); break;
        }
    }

    private void MsPause()
    {
        if (_mpState != MpState.Playing) return;
        MpFreezeAt(MpSharedT());
    }

    // (d) → count-in (if any; the posed group stays paused through it), then Resume from the posed time.
    private void MsPlayFromHere()
    {
        if (_mpState != MpState.Frozen || MpCounting) return;
        if (_mpHideWin) MpHideForPlay();
        int sec = MpCountValues[_mpCountIdx];
        if (sec <= 0) { MpResume(); return; }
        _mpErr = "";
        _mpCountResume = true;
        _mpBadgeSub = MpBadgeText();
        _mpBadgeGen = _msLangGen;
        _mpCountEnd = MpNow + sec;
        _mpCountEpoch = _mpEpoch.Value;
        _mpBadge?.SetVisible(true);
        MpStatusDirty();
        MpStageLog($"count-in {sec} s → play from {MpTime(_mpFrozenT)}");
    }

    // (d) From stopped: prepare everyone (the Play all load, no count-in / hide) and pose them paused at t.
    private void MsPoseFromStopped(float t)
    {
        if (!MsCanPose) return;
        _msPoseAt = MathF.Max(0f, t);
        MpPlayAll();                                   // MpStartGroup (now or after the load) consumes _msPoseAt
        if (_mpState == MpState.Idle) _msPoseAt = -1f; // didn't start (error line says why)
    }

    // MpStartGroup, after the group came up paused at a pose: everyone posed now + the green frame-row line.
    private void MsPosedDone()
    {
        MpPushAll(MpScrubFade);
        _msPosedFrame = _mpGroupStart + (int)MathF.Round(_mpFrozenT * _mpGroupFps);
        _msPosedAt = MpNow;
        MpStageLog($"posed from stopped at frame {_msPosedFrame} (paused)");
    }

    private bool MsPosedFlashOn => _mpState == MpState.Frozen && _msPosed && MpNow - _msPosedAt < MsFlashSec;

    private string MsPosedText()
    {
        if (_msPosedKey != _msPosedFrame || _msPosedGen != _msLangGen)
        {
            _msPosedKey = _msPosedFrame; _msPosedGen = _msLangGen;
            _msPosedText = LF("ms.frame.posed", Inv(_msPosedFrame));
        }
        return _msPosedText;
    }

    // Frame-row hint (right side): what the row does in this state.
    private string MsFrameHint() => _mpState switch
    {
        MpState.Playing => L("ms.frame.hintPlaying"),
        MpState.Frozen  => L("ms.frame.hintPaused"),
        _               => L("ms.frame.hintStopped"),
    };

    // PLAY caption hint: "paused · everyone holds the pose" while paused, else "everyone in sync · <play key>".
    private string MsPlayCaptionHint() => _mpState == MpState.Frozen ? L("ms.play.hintPaused") : MsPlayHint();

    // Frame-row right side: the hint, or the green posed line for ~3 s after a pose from stopped.
    private HudElement MsFrameHintCell() => new CellElement(new ConditionalElement(() => MsPosedFlashOn,
        new RowElement(new HudElement[]
        {
            new SpacerElement(0f),   // flexible: the line sits at the right edge
            MsCheck(() => true),
            new TextElement(MsPosedText, Color: () => StatusOn, NoWrap: true),
        }, Gap: 4f),
        new TextElement(MsFrameHint, Color: () => MutedColor(), Width: 1f, Align: TextAlign.Right, NoWrap: true) { Ellipsize = true }),
        Weight: 1f);
}
