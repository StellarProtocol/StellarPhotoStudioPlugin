using System;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — BODY chip (approved 2026-11-18, motion-player-APPROVED.md "Addendum APPROVED — BODY chip"). Body ON =
// every dancer's body follows its motion (today). Body OFF = no body clip on anyone: each dancer's layer-0 entry is
// released and the body handed back to the game (the same ResetAction + PlayCurrentState reset Stop uses), so copies
// return to their idle stance and "You" is back to normal — while the per-tick drive keeps running for the FACES only
// (MpDriveWanted is unchanged: dancers stay Driven, MpDriveFrame / MpPushAll skip the body part). Body ON again during
// play: the released dancers are not Laid any more, so the next drive tick (or, frozen, the re-pose below) lays them at
// the CURRENT shared time through MpPushDancer — no restart, the clock and the music never notice.
//
// Faces never depend on the body: they sample the shared clock per dancer (MpFaceFrame, .Face.cs), never d.LastNorm
// (which stays -1 while no body clip is laid). The body reset (ResetAction + PlayCurrentState) also resets the game's
// head state, so a released dancer's face is released too and re-attaches on the next tick (fresh head comp + every
// layer resent); laying the body again forces a resend (MpPushDancer). "You" with Body OFF is not let go on walking —
// the game owns the body anyway, only the face is ours; Body ON re-baselines the walk watch at the current spot.
//
// Body and Face can't both be off: while one is off the other chip is LOCKED ON — drawn in its normal ON look (accent
// on tint), just not clickable (not the recessed/disabled look: it is on, and that is what it should say). Both persisted.
internal sealed partial class MotionStudio
{
    private const string MpBodyCfgKey = "motionstudio_body";
    private const float  MpBodyW = 64f;

    private bool _mpBodyOn = true;               // Body chip (persisted)

    // After InitMpFace: a hand-edited config with both off would leave nothing to play → body back on.
    private void InitMpBody()
    {
        _mpBodyOn = _cfg.Get<bool>(MpBodyCfgKey, true);
        if (!_mpBodyOn && !_mpFaceOn) _mpBodyOn = true;
    }

    private void MpToggleBody()
    {
        if (_mpBodyOn && !_mpFaceOn) return;   // the last thing that moves stays on (chip is recessed anyway)
        _mpBodyOn = !_mpBodyOn;
        _cfg.Set<bool>(MpBodyCfgKey, _mpBodyOn);
        _cfg.Save();
        if (!_mpBodyOn) MpBodyReleaseAll();
        else
        {
            if (MpYou.Driven) MpRebasePos();   // You may have walked while the body was the game's: dance from here
            if (_mpState == MpState.Frozen) MpPushAll(MpScrubFade);   // playing: the drive tick lays them
        }
        MpDriveSync();
    }

    // Body back to the game on every dancer that has our clip on it; Clip / Driven stay so the face keeps following and
    // Body ON can lay the clip again. Stop's own reset (MpRelease reset: true) — layer 0 is never stopped (Anim.cs).
    private void MpBodyReleaseAll()
    {
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null || !d.Laid) continue;
            try { MpRelease(d, MpStopFade, reset: true); }
            catch (Exception ex) { _services.Log.Warning($"[MotionStudio] body off: {ex.Message}"); }
            d.Laid = false;
            d.LastNorm = -1f;
            MpFaceRelease(d);   // the reset dropped our head clips too: re-attach + resend on the next tick
        }
    }

    // A chip while `enabled`, else the same chip LOCKED ON: TabChip's ON look (accent label on the accent tint, same
    // 64 × 24) without the SelectableElement, so it neither hovers nor clicks. Only shown while the other chip is off,
    // i.e. while this one is necessarily on.
    private HudElement MpChipIf(Func<bool> enabled, string labelKey, float width, Func<bool> on, Action onClick) =>
        new ConditionalElement(enabled, TabChip(labelKey, width, on, onClick), MpLockedOnChip(labelKey, width));

    private HudElement MpLockedOnChip(string labelKey, float width) => new CellElement(
        new BubbleElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, ChipStrutHeight),
                new TextElement(() => L(labelKey), Align: TextAlign.Center, NoWrap: true,
                        Color: () => EnsureContrast(Menu.MenuAccent, Over(Menu.MenuAccent with { A = 0.25f }, PanelColor()), 3f))
                    { Bold = true, CenterCaps = true },
            }, Gap: 0.01f, Justify: RowJustify.Center))
        { FillColorFn = () => Over(Menu.MenuAccent with { A = 0.25f }, PanelColor()), PaddingX = 4f, PaddingY = 1f, MaxWidth = width,
          CornerRadius = RoundRadius(ChipStrutHeight + 2f) },
        Width: width);
}
