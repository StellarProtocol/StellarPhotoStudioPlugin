using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the main window frame (REDESIGN APPROVED 2026-12-01, motion-player-friendly.html §1): 900 px, two
// columns, FIXED height in every state.
//
//   ToolHeader   accent tile + dancing figure, live status (MotionStudio.cs MpUpdateStatus) + amber "many dancers" tail
//   LEFT  470    SONG (.SongPanel.cs) · DANCERS (.Dancers.cs — fills the rest of the column with its scrolling cards)
//   RIGHT 396    PLAY (.PlayPanel.cs) · MUSIC (.Music.cs) · CAMERA (.CameraPanel.cs) · MORE (.MorePanel.cs)
//   footer       one green / red line for what a click just did (~3 s), fixed 18 px high (empty when idle)
//
// Fixed height: every panel keeps the same rows in every state (empty / loading / playing / no files), the dancer list has
// a fixed viewport, and the two columns are balanced by MsDancerListH (a RowElement centres its children vertically and
// can't stretch them — WindowBuilder-Patterns "Side-by-side panels can't be equal height" — so the LEFT column is sized to
// match the right one; any rounding difference only centres the shorter column by a pixel or two).
//
// "Done" feedback (house R13): Use this song / Save setup / Move here put a green sentence in the header for ~3 s (with a
// pre-drawn check mark in front — "✓" is not in the UI font, KB Stellar-Design-Language §"Localized plugins") and the
// same sentence in the footer; a problem (song still being read, nothing to use, can't save) goes to the footer in red.
// The flash keeps WHAT happened (kind + names / the use result), so the words follow a language switch while shown.
internal sealed partial class MotionStudio
{
    private const float MsWinW = 900f, MsBodyW = MsWinW - 24f;                 // 876: GlassMenu body inset 12 each side
    private const float MsLeftW = 470f, MsColGap = 10f, MsRightW = MsBodyW - MsLeftW - MsColGap;   // 396
    private const float MsLeftInner = MsLeftW - 20f, MsRightInner = MsRightW - 20f;               // 450 / 376 (panel pad 10)
    private const float MsFootH = 18f, MsFlashSec = 3f, MsCheckUnits = 14f;
    // Inner width shared by the older helpers (FixesWindow tail, frame row): the right column's panels.
    private const float MpInnerW = MsRightInner, MpRowGap = 8f, MpPillInset = 2f * (PillPadX + SelectablePadX);
    private const float MpScrollLane = 9f;   // a VirtualList always reserves its scrollbar strip (WindowBuilder-Patterns)

    // ── flash (what a click just did) ─────────────────────────────────────────────────────────────────────────────
    private enum MsFlashKind { None, Loaded, Saved, Moved, UseProblem, SaveFail }

    private MsFlashKind _msFlash;
    private float _msFlashAt = -100f;
    private string _msFlashWho = "";     // Moved: who; Saved: song name
    private int _msFlashN;               // Saved: dancers saved
    private MsUseResult? _msFlashUse;    // Loaded / UseProblem
    private string _msFlashText = "";
    private int _msFlashTextGen = -1;
    private MsFlashKind _msFlashTextKind;
    private float _msFlashTextAt;

    private void MsFlash(MsFlashKind kind, string who = "", int n = 0, MsUseResult? use = null)
    {
        _msFlash = kind; _msFlashAt = MpNow; _msFlashWho = who; _msFlashN = n; _msFlashUse = use;
        MpStatusDirty();
    }

    private bool MsFlashOn => _msFlash != MsFlashKind.None && MpNow - _msFlashAt < MsFlashSec;
    private bool MsFlashOk => _msFlash is MsFlashKind.Loaded or MsFlashKind.Saved or MsFlashKind.Moved;

    // Built once per flash (and per language) — the Funcs below hand back the same string every refresh.
    private string MsFlashText()
    {
        if (!MsFlashOn) return "";
        if (_msFlashTextKind == _msFlash && _msFlashTextAt == _msFlashAt && _msFlashTextGen == _msLangGen) return _msFlashText;
        _msFlashTextKind = _msFlash; _msFlashTextAt = _msFlashAt; _msFlashTextGen = _msLangGen;
        _msFlashText = _msFlash switch
        {
            MsFlashKind.Loaded     => _msFlashUse != null ? MsUseSentence(_msFlashUse) : "",   // MotionStudio.SongPanel.cs
            MsFlashKind.UseProblem => _msFlashUse != null ? MsUseSentence(_msFlashUse) : "",
            MsFlashKind.Saved      => LF("ms.save.done", _msFlashWho, MsDancers(_msFlashN)),
            MsFlashKind.Moved      => LF("ms.moved", _msFlashWho),
            MsFlashKind.SaveFail   => L("ms.save.fail"),
            _ => "",
        };
        return _msFlashText;
    }

    // Header override while a green flash shows (MpUpdateStatus asks first). Keyed on the flash moment + language, so the
    // regular line comes back by itself when it expires; an error line wins over it.
    private bool MsFlashStatus()
    {
        if (_mpErr.Length > 0 || !MsFlashOn || !MsFlashOk) return false;
        long key = (7L << 40) ^ ((long)(_msLangGen & 0x7f) << 48) ^ (long)(_msFlashAt * 1000f);
        if (key == _mpStatusKey) return true;
        _mpStatusKey = key;
        _mpStatus = MsFlashText();
        _mpStatusTone = 1;
        _mpStatusCheck = true;
        return true;
    }

    private ColorRgba MsFootColor() => MsFlashOk ? StatusOn : ErrorText;

    // ── check mark (pre-drawn white glyph, tinted) ────────────────────────────────────────────────────────────────
    private static readonly int[] MsCheckSizes = { 10, 11, 12, 14, 16, 18, 21, 24 };
    private float _msCheckScale = -1f;
    private byte[]? _msCheckPicked;

    private byte[]? MsCheckPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _msCheckScale && _msCheckPicked != null) return _msCheckPicked;
        _msCheckScale = scale;
        float want = MsCheckUnits * scale;
        int pick = MsCheckSizes[^1];
        foreach (int s in MsCheckSizes) if (s >= want - 0.05f) { pick = s; break; }
        return _msCheckPicked = CachedPng("check-" + Inv(pick) + ".png") ?? _msCheckPicked;
    }

    // A 14-unit check in a fixed 16 px cell, shown only while `show` (no Else: it leaves the row, gap included).
    private HudElement MsCheck(Func<bool> show, Func<ColorRgba>? tint = null) => new ConditionalElement(show,
        new CellElement(new RowElement(new HudElement[]
        {
            new ImageElement(MsCheckPng, (int)MsCheckUnits, (int)MsCheckUnits) { Live = true, Tint = () => tint?.Invoke() ?? StatusOn },
        }, Gap: 0.01f, Justify: RowJustify.Center), Width: MsCheckUnits + 2f));

    // Header status line: takes the row's leftover width (fill + ellipsize, as MsFill). Playing, it carries the time and
    // changes at every live step → a live box (fw 2.38+, .LiveBox.cs): fill width × MsFootH (the house 18 px line strut
    // for a 14 px text, as the footer), so a step re-lays-out only the box, not the whole window.
    private HudElement MsStatusCell()
    {
        var text = new TextElement(MsLiveStatus, Color: () => MpStatusColor(), Width: 1f, NoWrap: true) { Ellipsize = true };
        return MsTryBox("ms.status", text, 0f, MsFootH, out var box) ? new CellElement(box, Weight: 1f) : MsFill(text);
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildMsRoot() => new ColumnElement(new HudElement[]
    {
        // BETA chip (user 12-02): the Add monster header's caution chip (MsTitleWithChip, Style.cs)
        // DEV chip right of it while Developer Mode is on (Maestro Link, MotionStudio.LinkUi.cs)
        ToolHeader(AccentIconBox(MpIconPng, ToolIconSize, ToolGlyphSize),
            new RowElement(new HudElement[] { MsTitleWithChip(() => L("ms.title"), "ms.beta"), MsDevChip() }, Gap: 6f),
            new RowElement(new HudElement[]
            {
                MsCheck(() => _mpStatusCheck),
                MsStatusCell(),   // playing: rebuilt with the time label (.LiveUi.cs), in a live box on fw 2.38+
                new TextElement(() => _mpStatusWarn, Color: () => EnsureContrast(MpWarnAmber, Menu.MenuBackground, PillMinContrast),
                    NoWrap: true),
            }, Gap: 4f)),
        new RowElement(new HudElement[]
        {
            new CellElement(new ColumnElement(new HudElement[] { MsSongPanel(), MsDancersPanel() }, Gap: 8f), Width: MsLeftW),
            new CellElement(new ColumnElement(new HudElement[]
                { MsPlayPanel(), MpMusicPanel(), MpCameraPanel(), MsMorePanel() }, Gap: 8f), Width: MsRightW),
        }, Gap: MsColGap),
        // Footer: fixed height (strut), the line ellipsized. Plain text (the fixed 14 px face), NOT the 12 px RichEmoji path:
        // the sentence carries file / player names, and a stray '<' in one would be read as a rich-text tag.
        new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MsFootH),
            MsCheck(() => MsFlashOn && MsFlashOk),
            MsFill(new TextElement(MsFlashText, Color: () => MsFootColor())),
        }, Gap: 4f),
    }, Gap: 8f);
}
