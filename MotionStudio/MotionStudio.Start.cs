using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — count-in + Hide window + hotkeys (addendum APPROVED 2026-11-20; in the redesigned window the Count-in
// dropdown and the Hide window chip sit in PLAY row 4 and the play binding in the PLAY caption hint — .PlayPanel.cs).
//
//   Play all (button or the play hotkey) → Hide window ON hides the Motion Studio window + its child windows (Clone player,
//   Add monster, Motion fixes) at once, BEFORE the count → count-in > 0 shows a small passive badge top-centre and runs
//   off the framework clock (IFramework.TimeNow) → at 0 the badge goes and the EXISTING Play-all path runs (MpPlayAll), so
//   music + camera + dancers start together exactly as before. Off = MpPlayAll right away (today's behaviour).
//   The count holds no game state: a group already on stage is stopped when the count STARTS (its camera released), and
//   nothing is converted / driven / captured until 0 — so cancelling is just clearing the deadline.
//   The window comes back on Stop / Cancel (pill or hotkey), or the show hotkey / launcher tile (OpenMotionPlayer). A dance
//   that ends on its own (no Loop) holds its last pose and leaves the window hidden. Only a window WE hid comes back.
//
// Hotkeys (framework IHotkeys, bound in Stellar Settings → Hotkeys) — ALL declared UNBOUND (no default chord; Motion
// Studio, user 2026-12-01; the Experiment copy had F7 / Shift+F7 / Alt+F7): photostudio.motionstudio.play (Play all, or
// Stop / Cancel when a count, a load or a group is active) · photostudio.motionstudio.freeze (Pause / Resume / Play from
// here while a group is on stage — the primary PLAY pill's toggle, MotionStudio.Pause.cs; the id is kept so existing
// bindings survive) · photostudio.motionstudio.window (show / hide). All gated
// in-world (IsActive), so outside it the keys reach the game untouched. The PLAY hint shows the CURRENT play binding
// only, and nothing while it is unbound (MsPlayHint, rebuilt only when it changes).
//
// Performance: the count is one float deadline checked by the existing 10 Hz tick; badge / status Funcs read cached
// strings (digits built once, option captions once per theme / language, the badge sub-line once per count) — no
// per-refresh allocation. The badge window is prebuilt and only renders while counting.
internal sealed partial class MotionStudio
{
    private const string MpCountCfgKey = "motionstudio_countin", MpHideWinCfgKey = "motionstudio_hide_window";
    private const float  MpBadgeW = 300f, MpBadgeY = 96f;   // 1440p canvas units, centred on the 2560-wide canvas

    private static readonly int[] MpCountValues = { 0, 3, 5, 10 };
    private static readonly string[] MpCountDigits = { "", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10" };

    private int   _mpCountIdx = 2;      // index into MpCountValues (persisted as seconds; default 5 s)
    private bool  _mpHideWin = true;    // Hide window chip (persisted)
    private float _mpCountEnd;          // framework-clock deadline of the running count-in; 0 = no count
    private int   _mpCountEpoch;        // _mpEpoch when the count started: a Stop since then means it never starts (.Stop.cs)
    private bool  _mpHidByPlay;         // WE hid the window for a Play all → bring it back on Stop / Cancel
    private string _mpBadgeSub = "";    // "<first dancer's motion> · F7 to cancel", built once per count (+ language)
    private int _mpBadgeGen = int.MinValue;

    private IHotkeyAction? _mpKeyPlay, _mpKeyFreeze, _mpKeyWindow;
    private IWindowControl? _mpBadge;

    // Dropdown captions: muted "Count-in" <color> span + the value. The Pill trigger draws its whole caption bold and the
    // option list reuses these strings (no separate caption / prefix on the Pill dropdown), so "Count-in" is muted but
    // bold, and the list rows read "Count-in 5 s" too — the prototype's regular-weight prefix isn't reachable without a fw
    // change. Rebuilt on a theme or language switch only.
    private readonly string[] _mpCountOpts = new string[4];
    private ColorRgba _mpCountOptsMuted;
    private bool _mpCountOptsBuilt;

    private bool MpCounting => _mpCountEnd > 0f;
    private int  MpCountLeft => Math.Clamp((int)MathF.Ceiling(_mpCountEnd - MpNow), 1, 10);

    private void InitMpStart()
    {
        int sec = _cfg.Get<int>(MpCountCfgKey, 5);
        int idx = Array.IndexOf(MpCountValues, sec);
        _mpCountIdx = idx >= 0 ? idx : 2;
        _mpHideWin = _cfg.Get<bool>(MpHideWinCfgKey, true);

        var hk = _services.Hotkeys;
        _mpKeyPlay = hk.DeclareAction(new HotkeyAction("photostudio.motionstudio.play", _loc.T("ms.hotkey.play"), null)
            { IsActive = MpInWorld }, MpPlayHotkey);
        _mpKeyFreeze = hk.DeclareAction(new HotkeyAction("photostudio.motionstudio.freeze", _loc.T("ms.hotkey.pause"), null)
            { IsActive = () => MpGroupActive && MpInWorld() }, MpFreezeHotkey);
        _mpKeyWindow = hk.DeclareAction(new HotkeyAction("photostudio.motionstudio.window", _loc.T("ms.hotkey.window"), null)
            { IsActive = MpInWorld }, MpWindowHotkey);

        RegisterMpBadge();
    }

    private void DisposeMpStart()
    {
        _mpKeyPlay?.Dispose(); _mpKeyPlay = null;
        _mpKeyFreeze?.Dispose(); _mpKeyFreeze = null;
        _mpKeyWindow?.Dispose(); _mpKeyWindow = null;
        _mpCountEnd = 0f;
        _mpBadge?.SetVisible(false);
    }

    // Logout: no count survives, nothing to bring back at the next login.
    private void MpStartLogout()
    {
        _mpCountEnd = 0f;
        _mpHidByPlay = false;
        _mpBadge?.SetVisible(false);
    }

    // ── Play all / Stop / Cancel (button + hotkey) ────────────────────────────────────────────────────────────────
    private void MpPlayAllStart()
    {
        if (MpCounting || !MpCanPlay) return;
        _msPoseAt = -1f;   // a Play all plays (a pose from stopped goes through MsPoseFromStopped)
        MpLkLocalStop();   // a local Play all takes over from the room's dance (on this PC only; .LinkSync.cs)
        if (_mpHideWin) MpHideForPlay();
        int sec = MpCountValues[_mpCountIdx];
        if (sec <= 0) { MpPlayAllNow(); return; }
        if (MpGroupActive) MpStopGroup(reset: true);   // the camera must not keep the view through the count
        _mpErr = "";
        _mpBadgeSub = MpBadgeText();
        _mpBadgeGen = _msLangGen;
        _mpCountEnd = MpNow + sec;
        _mpCountEpoch = _mpEpoch.Value;
        _mpBadge?.SetVisible(true);
        MpStatusDirty();
        MpStageLog($"count-in {sec} s (hide window {_mpHideWin})");
    }

    // The existing path; if it didn't start (a stage change made it unplayable, or it failed) the window comes back.
    private void MpPlayAllNow()
    {
        MpPlayAll();
        if (_mpState == MpState.Idle || _mpErr.Length > 0) MpShowBack();
    }

    // 10 Hz (MpTickFn, before its idle early-return): the count reaching 0 starts the group.
    private void MpCountTick()
    {
        if (!MpCounting) return;
        if (_mlCount) return;   // the room's count: its start instant is checked per frame off the Link clock (.LinkSync.cs)
        if (!MpInWorld()) { MpCountCancel(); return; }   // loading screen / teleport mid-count: nothing to start into
        if (MpNow < _mpCountEnd) return;
        _mpCountEnd = 0f;
        _mpBadge?.SetVisible(false);
        MpStatusDirty();
        if (!_mpEpoch.IsCurrent(_mpCountEpoch))   // a Stop / Cancel came in during the count: start nothing
        {
            _mpCountResume = false;
            MpStageLog("count-in: stopped during the count — not starting");
            MpShowBack();
            return;
        }
        if (!_mpCountResume) { MpPlayAllNow(); return; }
        _mpCountResume = false;   // Play from here (MotionStudio.Pause.cs): the posed group plays on from its time
        if (_mpState == MpState.Frozen) MpResume(); else MpShowBack();
    }

    private void MpCountCancel()
    {
        if (!MpCounting) return;
        _mpCountEnd = 0f;
        _mpCountResume = false;
        _mpBadge?.SetVisible(false);
        MpStatusDirty();
        MpStageLog("count-in cancelled");
        MpShowBack();
    }

    // Stop slot while a count or a load runs.
    // While linked these stop the ROOM's dance on this PC only (the next room song starts it again).
    private void MpCancelAny()
    {
        MpLkLocalStop();   // a room count: ends it + its held load
        MsRestoreCancel("Cancel");   // a saved line-up still being rebuilt (.SongRestore.cs)
        if (MpCounting) { MpCountCancel(); return; }
        MpCancel();
        MpShowBack();
    }

    private void MpStopFromUser()
    {
        MsRestoreCancel("Stop");
        MpLkLocalStop();
        MpStop();
        MpShowBack();
    }

    private void MpPlayHotkey()
    {
        if (MpCounting || _mpState == MpState.Loading) MpCancelAny();
        else if (MpGroupActive) MpStopFromUser();
        else MpPlayAllStart();
    }

    // Pause / Resume / Play from here: the primary PLAY pill (MotionStudio.Pause.cs).
    private void MpFreezeHotkey()
    {
        if (MpGroupActive) MsPrimaryClick();
    }

    private void MpWindowHotkey()
    {
        if (_mpWindow.IsShown) MpHideWindows();
        else OpenMotionPlayer();   // clears _mpHidByPlay
    }

    // ── hide / show back ──────────────────────────────────────────────────────────────────────────────────────────
    private void MpHideForPlay()
    {
        if (!_mpWindow.IsShown) return;   // already closed: nothing of ours to bring back later
        MpHideWindows();
        _mpHidByPlay = true;
    }

    private void MpHideWindows()
    {
        _mpWindow.SetVisible(false);
        CloseClonePlayer();
        CloseAddMonster();
        CloseMotionFixes();
        MpfCloseTip();   // any help popover (SONG / T-pose "?" live in the main window)
    }

    private void MpShowBack()
    {
        if (!_mpHidByPlay) return;
        _mpHidByPlay = false;
        if (MpInWorld()) OpenMotionPlayer();
    }

    // ── settings ──────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpPickCountIn(int i)
    {
        if (i < 0 || i >= MpCountValues.Length || i == _mpCountIdx) return;
        _mpCountIdx = i;
        _cfg.Set<int>(MpCountCfgKey, MpCountValues[i]);
        _cfg.Save();
    }

    private void MpToggleHideWin()
    {
        _mpHideWin = !_mpHideWin;
        _cfg.Set<bool>(MpHideWinCfgKey, _mpHideWin);
        _cfg.Save();
    }

    // Rebuilt only on a theme switch (the muted span carries the colour).
    private IReadOnlyList<string> MpCountOptions()
    {
        var muted = MutedColor();
        if (_mpCountOptsBuilt && muted.Equals(_mpCountOptsMuted)) return _mpCountOpts;
        _mpCountOptsBuilt = true;
        _mpCountOptsMuted = muted;
        string pre = "<color=#" + Hex(muted) + ">" + L("ms.count.label") + "</color> ";
        for (int i = 0; i < _mpCountOpts.Length; i++)
            _mpCountOpts[i] = pre + (MpCountValues[i] == 0 ? L("ms.count.off") : LF("ms.count.sec", Inv(MpCountValues[i])));
        return _mpCountOpts;
    }

    // First dancer's motion (You, else the first copy with one) + " · <play key> to cancel" when the key is bound.
    private string MpBadgeText()
    {
        string name = MpFirstMotionName();
        string cancel = _mpKeyPlay?.CurrentBinding is { } k ? LF("ms.badge.cancel", k.ToString()) : "";
        return name.Length > 0 && cancel.Length > 0 ? name + " · " + cancel : name + cancel;
    }

    // You's motion, else the first copy with one ("" = nobody). Also the room-start badge (.LinkSync.cs).
    private string MpFirstMotionName()
    {
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i]?.Motion is { } m) return m.Name;
        return "";
    }

    // The badge sub-line follows a language switch while it shows.
    private string MpBadgeSub()
    {
        if (MpCounting && _mpBadgeGen != _msLangGen) { _mpBadgeGen = _msLangGen; _mpBadgeSub = _mlCount ? MlBadgeText() : MpBadgeText(); }
        return _mpBadgeSub;
    }

    // ── countdown badge (passive overlay, top-centre) ─────────────────────────────────────────────────────────────
    // House tile: the card fill of the callout cards (menu background pulled toward black, translucent), radius 10, a big
    // bold number over a muted 12 px sub-line. Fixed width with centred, ellipsized texts → the bubble never re-measures.
    private void RegisterMpBadge()
    {
        const float pad = 14f, tw = MpBadgeW - 2f * pad;
        var card = new BubbleElement(new ColumnElement(new HudElement[]
        {
            new TextElement(() => MpCounting ? MpCountDigits[MpCountLeft] : "", Color: () => TextColor(), Width: tw,
                Align: TextAlign.Center, NoWrap: true, FontSize: 30) { Bold = true, Height = 36f },
            new TextElement(MpBadgeSub, Color: () => MutedColor(), Width: tw, Align: TextAlign.Center, NoWrap: true,
                FontSize: 12) { RichEmoji = true, Ellipsize = true },
        }, Gap: 0.01f))
        {
            FillColorFn = () => MechCardFill(0.88f), CornerRadius = 10f, PaddingX = pad, PaddingY = 6f, MaxWidth = MpBadgeW,
        };
        _mpBadge = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          "photostudio.motionstudio.countdown",
                Title:       _loc.T("ms.badge.title"),
                DefaultRect: new WindowRect((2560f - MpBadgeW) / 2f, MpBadgeY, MpBadgeW, 0f),
                Category:    WindowCategory.HUD,
                Style:       WindowPanelStyle.Borderless)
            {
                // Passive: purely visual, every press falls through to the game (no input capture).
                Draggable = false, Closable = false, StartVisible = false, Passive = true, Prebuild = true,
                ShouldRender = () => MpCounting && MpInWorld(),
            },
            Root: new RowElement(new HudElement[] { card }, Gap: 0.01f, Justify: RowJustify.Center),
            OnClose: () => { }));
        _windows.Add(_mpBadge);
    }
}
