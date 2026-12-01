using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Clone player" child window (experiment.cloneplayer) — approved addendum CLONE PLAYER 2026-11-18
// (_scratch\prototypes\motion-player-clone-player.html). 400 px, opened from the STAGE "Add player…" pill centred on the
// Motion Studio and in front (WindowCenterer.OpenCentred, house rule):
//   ToolHeader   40 px accent tile + pre-drawn "people" glyph (tools/icons/gen-people-icon.py), "Clone player", status
//   SEARCH       "name or UID · only you see the copy": text input (Enter searches) + Primary "Search" pill (70 px;
//                recessed "Wait N s" while the game's search cooldown runs, recessed while a search is out)
//   MATCHES      "names can repeat: check UID": 40 px rows (bold name over muted "UID <showId> · <class> · Lv <n>") +
//                58 px "Add" (first row Primary, others Neutral) — MotionStudio.CloneRows.cs. 5 rows of height, scrolls
//                past 5; an empty / searching / nothing-found message fills the same height.
// States: empty · searching · nothing found · cooldown · adding ("…") · added (row green ~1 s, "✓ Added as Copy N", header
// ~3 s) · stage full (Add recessed + header) · failed (red sub-line). The add itself: MotionStudio.Clone.cs.
//
// Performance: the window has no per-frame work. The status line and the countdown label are rebuilt by the 4 Hz probe poll
// only while the window is shown and only when what they show changes; every row Func hands back cached strings.
internal sealed partial class MotionStudio
{
    private enum MpcFind { Found, NoneFound, Error, Cooldown }

    private const float MpcW = 400f;
    private const float MpcInnerW = MpcW - 24f - 20f;   // 356: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    private const float MpcSearchW = 70f, MpcAddW = 58f;
    private const float MpcInputW = MpcInnerW - MpcSearchW - MpRowGap;   // 278
    private const float MpcAddedFlashSec = 1f, MpcAddedNoteSec = 3f;

    private IWindowControl? _mpcWindow;
    private WindowCenterer _mpcCenterer = null!;

    private string _mpcQuery = "", _mpcAsked = "";
    private float _mpcCdUntil;                 // next search the game allows (MpNow)
    private int _mpcWaitN = -1;
    private string _mpcWaitLabel = "Search";
    private string _mpcMsg = MpcMsgEmpty;      // MATCHES panel while there are no rows
    private string _mpcFindNote = MpcIdleNote; // header line for the search state
    private int _mpcFindTone;

    private string _mpcStatus = MpcIdleNote;
    private int _mpcTone;                      // 0 muted · 1 green · 2 red

    private MpMatch? _mpcDoneFor, _mpcFailFor;
    private float _mpcDoneAt = -100f;
    private string _mpcDoneSub = "", _mpcDoneNote = "", _mpcFailNote = "", _mpcLoadingNote = "";

    private const string MpcMsgEmpty = "Type a name or UID and press Search";
    private const string MpcIdleNote = "Find a player · they join your stage as a copy";
    // Same line as the Motion Player header at 20 copies (addendum 20 COPIES).
    private static readonly string MpcFullNote = $"Stage is full ({MpMaxCopies}) · remove a copy first";
    private const string MpcFailSub  = "Couldn't load this player · try again";

    private void InitMpClone()
    {
        _mpcWindow = RegisterWindow("photostudio.motionstudio.cloneplayer", "Clone player", 29, BuildCloneRoot(), MpcW, MpInWorld);
        _mpcCenterer = new WindowCenterer(_services.Framework, _mpcWindow, WindowCenterer.CentreOf(_mpWindow));
    }

    // STAGE "Add player…": show → front → centre on the Motion Player (house open).
    private void OpenClonePlayer()
    {
        MpcUiTick();
        _mpcCenterer.OpenCentred();
    }

    private void CloseClonePlayer()
    {
        try { _mpcCenterer?.Stop(); } catch { }
        _mpcWindow?.SetVisible(false);
    }

    // ── state ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private bool MpcCanSearch => !_mpFindPending && MpNow >= _mpcCdUntil;
    private bool MpcCanAdd => _mpCloneJob == null && !MpMonBusy && _mpFetchOwner == MpFetchOwner.None && MpStageUsed < MpMaxCopies &&
                              _mpState != MpState.Loading && MpInWorld();

    private void MpcSearch()
    {
        string q = _mpcQuery.Trim();
        if (q.Length == 0 || !MpcCanSearch) return;
        if (!MpFindStart(q, fromProbe: false))
        {
            MpcSetFind("Search failed · try again", "Search failed · try again", 2);
            return;
        }
        MpcSearchStarted(q);
    }

    // A search went out (window or probe mpfind): rows cleared, "Searching…".
    private void MpcSearchStarted(string q)
    {
        _mpcAsked = q;
        _mpMatches.Clear();
        _mpcFailFor = null;
        _mpcScrollReset = true;
        MpcSetFind("Searching…", $"Searching for \"{q}\"…", 0);
    }

    // GhostLua's answer. cd = the game's search cooldown (Found / NoneFound) or the seconds still to wait (Cooldown).
    private void MpcSearchDone(MpcFind kind, float cd)
    {
        if (cd > 0f) _mpcCdUntil = MpNow + cd;
        string q = _mpcAsked;
        switch (kind)
        {
            case MpcFind.Found:
                int n = _mpMatches.Count;
                MpcSetFind("", n == 1 ? $"1 player named \"{q}\"" : $"{n.ToString(CultureInfo.InvariantCulture)} players named \"{q}\" · pick one", 0);
                break;
            case MpcFind.NoneFound: MpcSetFind($"No player found for \"{q}\"", $"No player found for \"{q}\"", 0); break;
            case MpcFind.Cooldown:  MpcSetFind(MpcMsgEmpty, "Too soon · the game limits how often you search", 0); break;
            default:                MpcSetFind("Search failed · try again", "Search failed · try again", 2); break;
        }
        _mpcScrollReset = true;
        MpcUiTick();
    }

    private void MpcSetFind(string msg, string note, int tone)
    {
        _mpcMsg = msg;
        _mpcFindNote = note;
        _mpcFindTone = tone;
    }

    // The add finished: row flashes ~1 s, "✓ Added as Copy N" on it and in the header ~3 s.
    private void MpcAdded(MpMatch m, int slot)
    {
        _mpcDoneFor = m;
        _mpcDoneAt = MpNow;
        string copy = MpSlotNames[slot];
        _mpcDoneSub = "✓ Added as " + copy;
        _mpcDoneNote = $"✓ Added {m.Name} as {copy}";
        _mpcFailFor = null;
        MpcUiTick();
    }

    private void MpcFailed(MpMatch m)
    {
        _mpcFailFor = m;
        _mpcFailNote = $"Couldn't load {m.Name} · try again";
        MpcUiTick();
    }

    // ── 4 Hz while shown (and on every state change): header line + countdown label ──────────────────────────────
    private void MpcUiTick()
    {
        int left = MpNow < _mpcCdUntil ? (int)MathF.Ceiling(_mpcCdUntil - MpNow) : 0;
        if (left != _mpcWaitN)
        {
            _mpcWaitN = left;
            _mpcWaitLabel = left > 0 ? $"Wait {left.ToString(CultureInfo.InvariantCulture)} s" : "Search";
        }
        string s;
        int tone = 0;
        var job = _mpCloneJob;
        if (_mpcDoneFor != null && MpNow - _mpcDoneAt < MpcAddedNoteSec) { s = _mpcDoneNote; tone = 1; }
        else if (job != null)
        {
            if (!ReferenceEquals(_mpcLoadingFor, job)) { _mpcLoadingFor = job; _mpcLoadingNote = $"Loading {job.Match.Name}'s look…"; }
            s = _mpcLoadingNote;
        }
        else if (MpStageUsed >= MpMaxCopies) s = MpcFullNote;
        else if (_mpcFailFor != null) { s = _mpcFailNote; tone = 2; }
        else { s = _mpcFindNote; tone = _mpcFindTone; }
        _mpcStatus = s;
        _mpcTone = tone;
    }

    private MpCloneJob? _mpcLoadingFor;

    private ColorRgba MpcStatusColor() => _mpcTone switch { 1 => StatusOn, 2 => ErrorText, _ => MutedColor() };

    // ── header art: the pre-drawn "people" glyph for the live canvas scale (same picker as the Motion Player's) ─────
    private float _mpcIconScale = -1f;
    private byte[]? _mpcIconPicked;

    private byte[]? MpcIconPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpcIconScale && _mpcIconPicked != null) return _mpcIconPicked;
        _mpcIconScale = scale;
        float want = ToolGlyphSize * scale;
        int pick = MpIconSizes.Length - 1;
        for (int i = 0; i < MpIconSizes.Length; i++) if (MpIconSizes[i] >= want - 0.05f) { pick = i; break; }
        return _mpcIconPicked = CachedPng("people-" + MpIconFiles[pick] + ".png") ?? _mpcIconPicked;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Fixed height in every state: the MATCHES list and its message box are the same height, the Search pill keeps 70 px.
    private HudElement BuildCloneRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(AccentIconBox(MpcIconPng, ToolIconSize, ToolGlyphSize), "Clone player",
            new TextElement(() => _mpcStatus, Color: () => MpcStatusColor(), NoWrap: true) { Ellipsize = true }),
        SectionPanel(() => "Search", () => "name or UID · only you see the copy",
            new RowElement(new HudElement[]
            {
                new CellElement(new InputElement(() => _mpcQuery, s => { _mpcQuery = s ?? ""; MpcSearch(); }, MpcInputW,
                    s => _mpcQuery = s ?? "") { SingleLine = true, AutoFocus = true }, Width: MpcInputW),
                new CellElement(new ConditionalElement(() => MpcCanSearch,
                    MpcTightPill(() => "Search", PrimaryFill, PrimaryText, MpcSearch, MpcSearchW),
                    MpcTightRecessed(() => MpNow < _mpcCdUntil ? _mpcWaitLabel : "Search", PanelColor, MpcSearchW)), Width: MpcSearchW),
            }, Gap: MpRowGap)),
        SectionPanel(() => "Matches", () => "names can repeat: check UID", MpcMatchesBody()),   // MotionStudio.CloneRows.cs
    }, Gap: 8f);

    // A pill whose label box is the whole width minus the selectable's own inset (no PillPadX struts): the 70 px Search
    // pill has to hold "Wait 10 s". Same 28 px height and r13 as every house pill; the recessed twin measures the same.
    private static HudElement MpcTightLabel(Func<string> label, Func<ColorRgba> text, float w) => new RowElement(new HudElement[]
    {
        new SpacerElement(0f, PillStrutHeight),
        new TextElement(label, Color: () => text(), Width: w - 2f * SelectablePadX, Align: TextAlign.Center, NoWrap: true,
            FontSize: 13) { Bold = true, CenterCaps = true },
    }, Gap: 0.01f, Justify: RowJustify.Center);

    private static HudElement MpcTightPill(Func<string> label, Func<ColorRgba> fill, Func<ColorRgba> text, Action onClick, float w) =>
        new BubbleElement(new SelectableElement(MpcTightLabel(label, text, w), OnClick: onClick))
        {
            FillColorFn = () => fill(), PaddingX = 0f, PaddingY = 0f, CornerRadius = RoundRadius(PillHeight),
        };

    private HudElement MpcTightRecessed(Func<string> label, Func<ColorRgba> behind, float w) =>
        new BubbleElement(MpcTightLabel(label, () => RecessedLabel(behind()), w))
        {
            FillColorFn = () => RecessShade, PaddingX = SelectablePadX, PaddingY = SelectablePadY, CornerRadius = RoundRadius(PillHeight),
        };
}
