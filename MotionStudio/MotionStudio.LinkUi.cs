using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio LINK — Developer Mode gate, the PLAY-panel row, the header status lines and the DEV chip (prototype
// _scratch\prototypes\ms-link-devmode.html option A, approved 2026-12-02).
//
// Developer Mode (IFramework.DeveloperMode / DeveloperModeChanged, as RaidManager's Mechanic Developer): the LINK row, the
// left-column balance spacer and the DEV chip sit in ConditionalElements on _msDev, so with Developer Mode OFF the window
// is exactly today's height and nothing Link-related runs (no socket — Join is the only thing that opens one). ON → the
// window grows by one 28 px row + its 6 px panel gap = 34 px, on BOTH columns (MsLinkBalance). Turning Developer Mode off
// while joined leaves the room (the room's dance stops, a window we hid comes back).
//
//   [muted "Link" 38] [code box 96, placeholder "room code"] [Join (Primary) / Leave (Neutral) 76] [‹ 28] [box 70] [› 28]
// Fixed cells summing to the PLAY panel's inner 376 with five 8 px gaps (38 + 96 + 76 + 28 + 70 + 28 + 40), so nothing
// jumps and the stepper sits at the right edge without a flexible spacer (a spacer would cost a sixth gap the row hasn't
// got). Join and Leave swap in the same 76 px slot (label box 52: "Umalis" / "Sumali" ≈ 45 px bold 13). ‹ / › are the
// frame stepper's round icon buttons (28×28, r13), always enabled: the offset is a setting, live while playing.
//
// Code box: typing is sanitized to the code alphabet (upper case, 6 max) on every change, so Get() re-seeds the field with
// the clean text; it is locked while joined / joining. Offset box: same typed-vs-live pattern as the frame box
// (MotionStudio.FrameRow.cs): Get returns the typed text from the first keystroke until submit (Enter or blur);
// "+120", "-40 ms", "35" all parse; out of range clamps to ±2000.
//
// Header (MpLkStatus, called by MpUpdateStatus after the flash / error / count-in lines): cached per key (+ language), so
// the string is rebuilt only when what it shows changes (state, whole second). A LOCAL group on stage keeps its normal line.
internal sealed partial class MotionStudio
{
    private const float MlLabelW = 38f, MlCodeW = 96f, MlJoinW = 76f, MlOffBoxW = 70f;
    private static readonly ColorRgba MsInfoBlue = Rgb(0x9cc8ff);   // info chip colour (the SONG panel's blue tag)

    private bool _msDev;                 // framework Developer Mode, followed live
    private Action<bool>? _onMsDevChanged;

    private bool _mlOffEditing;
    private string _mlOffEdit = "";
    private int _mlOffTextFor = int.MinValue;
    private string _mlOffText = "";
    private readonly bool[] _mlStepHover = new bool[2];

    private long _mlStatusKey = long.MinValue;
    private string _mlStatusText = "";
    private int _mlStatusTone;

    // ── Developer Mode gate ───────────────────────────────────────────────────────────────────────────────────────
    private void InitMsDevMode()
    {
        try { _msDev = _services.Framework.DeveloperMode; } catch { _msDev = false; }
        _onMsDevChanged = OnMsDevChanged;
        try { _services.Framework.DeveloperModeChanged += _onMsDevChanged; } catch { }
    }

    private void DisposeMsDevMode()
    {
        try { if (_onMsDevChanged != null) _services.Framework.DeveloperModeChanged -= _onMsDevChanged; } catch { }
    }

    // Main thread (framework contract).
    private void OnMsDevChanged(bool on)
    {
        try
        {
            _msDev = on;
            if (!on)
            {
                if (_mlPhase != MlPhase.Off) MpLkEnd("", showBack: true);
                _mlErrKey = "";
                _mlOffEditing = false;
            }
            MpStatusDirty();
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] developer mode switch: {ex.Message}"); }
    }

    // ── code box ──────────────────────────────────────────────────────────────────────────────────────────────────
    private string MpLkCodeGet() => _mlCode;

    private void MpLkCodeChange(string? s)
    {
        if (_mlPhase != MlPhase.Off) return;
        _mlCode = MlSanitize(s ?? "");
    }

    private void MpLkCodeSubmit(string? s) => MpLkCodeChange(s);

    // ── offset box ────────────────────────────────────────────────────────────────────────────────────────────────
    private string MlOffsetLive()
    {
        if (_mlOffTextFor != _mlOffsetMs)
        {
            _mlOffTextFor = _mlOffsetMs;
            _mlOffText = _mlOffsetMs.ToString("+0;-0;+0", CultureInfo.InvariantCulture) + " ms";
        }
        return _mlOffText;
    }

    private string MpLkOffsetGet() => _mlOffEditing ? _mlOffEdit : MlOffsetLive();

    private void MpLkOffsetChange(string? s)
    {
        s ??= "";
        if (!_mlOffEditing && s == MlOffsetLive()) return;   // the echo of our own seed
        _mlOffEditing = true;
        _mlOffEdit = s;
    }

    private void MpLkOffsetSubmit(string? s)
    {
        if (!_mlOffEditing) return;   // blur / Enter with nothing typed
        _mlOffEditing = false;
        string t = (s ?? _mlOffEdit).Trim();
        if (t.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2).Trim();
        if (int.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                CultureInfo.InvariantCulture, out int v))
            MpLkSetOffset(v);
        _mlOffTextFor = int.MinValue;   // re-seed the live value next poll (also after a rejected entry)
    }

    // ── header status ─────────────────────────────────────────────────────────────────────────────────────────────
    // true = the link owns the header now (_mpStatus / _mpStatusTone set).
    private bool MpLkStatus()
    {
        if (!_msDev) return false;
        long key;
        var s = _mlSong;
        if (_mlPhase == MlPhase.Off)
        {
            if (_mlErrKey.Length == 0 || MpGroupActive) return false;
            key = 1;
        }
        else if (_mlPhase == MlPhase.Connecting) key = 2;
        else if (!_mlOnline) key = 3;
        else if (_mlDriving && MpGroupActive && s != null)
        {
            if (_mlPaused) key = (4L << 40) | (uint)(_mlPausedPos / 1000);
            else if (MpNow < _mlJoinedUntil) key = (5L << 40) | (uint)(_mlJoinedAtMs / 1000);
            else key = (6L << 40) | ((long)(s.DurationMs / 1000) << 20) | (uint)(MlRoomPosMs() / 1000);
        }
        // After the room's song ended the dance runs on (.LinkSync.cs song over): its own progress until the motion ends
        // (non-Loop part reached its end → holding the last pose = "waiting").
        else if (_mlDriving && MpGroupActive && !(_mpState == MpState.Playing && !_mpLoop && MpSharedT() >= MpPartLen - 0.001f))
            key = (8L << 40) | ((long)(int)MpPartLen << 20) | (uint)(int)MpSharedT();
        else if (_mlDriving && MpGroupActive) key = 7;
        else if (MpGroupActive || _mpState == MpState.Loading) return false;   // a local dance: the normal line
        else key = 7;
        key ^= (long)(_msLangGen & 0x7f) << 48;   // a language switch rebuilds the line

        if (key != _mlStatusKey)
        {
            _mlStatusKey = key;
            long kind = (key & ~(0x7fL << 48)) >> 40;
            switch (kind == 0 ? key & 0xff : kind)
            {
                case 1: _mlStatusText = L(_mlErrKey); _mlStatusTone = 3; break;
                case 2: _mlStatusText = LF("ms.link.st.joining", _mlCode); _mlStatusTone = 0; break;
                case 3: _mlStatusText = L("ms.link.st.lost"); _mlStatusTone = 3; break;
                case 4: _mlStatusText = LF("ms.link.st.paused", MpTime(_mlPausedPos / 1000f)); _mlStatusTone = 1; break;
                case 5: _mlStatusText = LF("ms.link.st.joined", MpTime(_mlJoinedAtMs / 1000f)); _mlStatusTone = 1; break;
                case 6:
                    _mlStatusText = LF("ms.link.st.playing", MpTime(MlRoomPosMs() / 1000f), MpTime(s!.DurationMs / 1000f));
                    _mlStatusTone = 1; break;
                case 8:
                    _mlStatusText = LF("ms.link.st.playing", MpTime(MpSharedT()), MpTime(MpPartLen));
                    _mlStatusTone = 1; break;
                default: _mlStatusText = LF("ms.link.st.waiting", _mlCode); _mlStatusTone = 1; break;
            }
        }
        _mpStatus = _mlStatusText;
        _mpStatusTone = _mlStatusTone;
        return true;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // PLAY panel row 6 (developer mode only).
    private HudElement MsLinkRow() => new ConditionalElement(() => _msDev, MpLinkRow());

    // Left column balance (MotionStudio.Window.cs fixed height): the DANCERS panel gains the same 28 px + 6 px gap the PLAY
    // panel does, between the list and its footer pills — the list viewport itself is a fixed-Height VirtualList.
    private HudElement MsLinkBalance() => new ConditionalElement(() => _msDev, new SpacerElement(0f, PillHeight));

    private HudElement MpLinkRow()
    {
        const float jw = MlJoinW - MpPillInset;
        return new RowElement(new HudElement[]
        {
            new CellElement(new TextElement(() => L("ms.link.label"), Color: () => MutedColor(), NoWrap: true) { Ellipsize = true },
                Width: MlLabelW),
            new CellElement(new InputElement(MpLkCodeGet, MpLkCodeSubmit, MlCodeW, MpLkCodeChange)
                { SingleLine = true, Placeholder = () => L("ms.link.code"), Locked = () => _mlPhase != MlPhase.Off }, Width: MlCodeW),
            MpPillCell(new ConditionalElement(() => _mlPhase == MlPhase.Off,
                PillOrRecessed(() => MlCanJoin, PrimaryButton(() => L("ms.link.join"), MpLkJoin, jw), () => L("ms.link.join"),
                    PanelColor, jw),
                NeutralButton(() => L("ms.link.leave"), MpLkLeaveClick, jw)), MlJoinW),
            MpLkStepBtn(0, "‹", -MlOffsetStep),
            new CellElement(new InputElement(MpLkOffsetGet, MpLkOffsetSubmit, MlOffBoxW, MpLkOffsetChange)
                { SingleLine = true }, Width: MlOffBoxW),
            MpLkStepBtn(1, "›", +MlOffsetStep),
        }, Gap: MpRowGap);
    }

    // The frame stepper's round icon button (MotionStudio.FrameRow.cs), always enabled.
    private HudElement MpLkStepBtn(int k, string glyph, int delta) => new CellElement(
        new BubbleElement(new SelectableElement(MpFrameGlyphRow(glyph, () => NeutralText()),
            OnClick: () => { _mlOffEditing = false; MpLkSetOffset(_mlOffsetMs + delta); })
        {
            Bare = true,   // the hover is the round fill, no square wash
            OnHover = over => _mlStepHover[k] = over,
        })
        {
            FillColorFn = () => _mlStepHover[k] ? Over(TextColor() with { A = 0.08f }, NeutralFill()) : NeutralFill(),
            CornerRadius = RoundRadius(MpFrStepW), PaddingX = 0f, PaddingY = 0f, MaxWidth = MpFrStepW,
        }, Width: MpFrStepW);

    // DEV chip right of BETA (developer mode only): the BETA chip's geometry (MsTitleWithChip, Style.cs) in the info blue —
    // label in blue (contrast-checked) on blue@0.18 over the window background.
    private ColorRgba MsDevChipFill() => Over(MsInfoBlue with { A = 0.18f }, Menu.MenuBackground);

    private HudElement MsDevChip() => new ConditionalElement(() => _msDev, new BubbleElement(new RowElement(new HudElement[]
    {
        new SpacerElement(0f, MsCautionChipH),   // height strut
        new TextElement(() => L("ms.dev"), Color: () => EnsureContrast(MsInfoBlue, MsDevChipFill(), PillMinContrast), NoWrap: true,
            FontSize: 11) { Bold = true, CenterCaps = true },
    }, Gap: 0.01f))
    {
        FillColorFn = () => MsDevChipFill(), CornerRadius = RoundRadius(MsCautionChipH), PaddingX = 7f, PaddingY = 0f,
        MaxWidth = 140f,
    });
}
