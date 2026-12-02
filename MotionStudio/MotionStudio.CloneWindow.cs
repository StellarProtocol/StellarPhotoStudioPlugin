using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Clone player" child window (experiment.cloneplayer) — approved addendum CLONE PLAYER 2026-11-18
// (_scratch\prototypes\motion-player-clone-player.html). 400 px, opened from the STAGE "Add player…" pill centred on the
// Motion Studio and in front (WindowCenterer.OpenCentred, house rule):
//   ToolHeader   40 px accent tile + pre-drawn "clone" glyph (tools/icons/gen-motionstudio-icons.py), "Clone player", status
//   SEARCH       "name or UID · only you see the copy": text input (Enter searches) + Primary "Search" pill (84 px;
//                recessed "Wait N s" while the game's search cooldown runs, recessed while a search is out)
//   MATCHES      "names can repeat: check UID": 40 px rows (bold name over muted "UID <showId> · <class> · Lv <n>") +
//                72 px "Add" (first row Primary, others Neutral) — MotionStudio.CloneRows.cs. 5 rows of height, scrolls
//                past 5; an empty / searching / nothing-found message fills the same height.
// States: empty · searching · nothing found · cooldown · adding ("…") · added (row green ~1 s, "Added as Copy N", header
// ~3 s) · stage full (Add recessed + header) · failed (red sub-line). The add itself: MotionStudio.Clone.cs.
// Localized (ms.clone.*): the search / add state is kept as WHAT happened (kind, query, count, match, slot) and its texts
// are rebuilt only when that state or the language (_msLangGen) changes, so a language switch relabels a message on screen.
//
// Performance: the window has no per-frame work. The status line and the countdown label are rebuilt by the 4 Hz probe poll
// only while the window is shown and only when what they show changes; every row Func hands back cached strings.
internal sealed partial class MotionStudio
{
    private enum MpcFind { Found, NoneFound, Error, Cooldown }
    private enum MpcFindState { Idle, Searching, Found, NoneFound, Cooldown, Error }

    private const float MpcW = 400f;
    private const float MpcInnerW = MpcW - 24f - 20f;   // 356: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    // Search pill 70 → 84: "Wait 10 s" / "Search" run ~1.3–1.6× longer in th / fil / id ("Maghanap", "Tunggu 10 d").
    // Add 58 → 72: "Tambah" / "Idagdag" / "เพิ่ม" need ~50 px of bold-13 label (house pill = label + 24).
    private const float MpcSearchW = 84f, MpcAddW = 72f;
    private const float MpcInputW = MpcInnerW - MpcSearchW - MpRowGap;   // 264
    private const float MpcAddedFlashSec = 1f, MpcAddedNoteSec = 3f;

    private IWindowControl? _mpcWindow;
    private WindowCenterer _mpcCenterer = null!;

    private string _mpcQuery = "", _mpcAsked = "";
    private float _mpcCdUntil;                 // next search the game allows (MpNow)
    private int _mpcWaitN = -1, _mpcWaitGen = -1;
    private string _mpcWaitLabel = "";
    // Search state (what happened) → _mpcMsg (MATCHES panel while there are no rows) + _mpcFindNote (header line), rebuilt
    // by MpcBuildFind only when the state or the language changes.
    private MpcFindState _mpcFind;
    private int _mpcFindN, _mpcFindGen = -1;
    private string _mpcMsg = "", _mpcFindNote = "";
    private int _mpcFindTone;

    private string _mpcStatus = "";
    private int _mpcTone;                      // 0 muted · 1 green · 2 red

    private MpMatch? _mpcDoneFor, _mpcFailFor;
    private int _mpcDoneSlot;
    private float _mpcDoneAt = -100f;
    private string _mpcDoneSub = "", _mpcDoneNote = "", _mpcFailNote = "", _mpcLoadingNote = "";
    private int _mpcDoneGen = -1, _mpcFailGen = -1, _mpcLoadingGen = -1;

    // Same line as the Motion Studio header at 20 copies (addendum 20 COPIES); MotionStudio.cs reads it too. Cold callers
    // only (state changes / the status rebuild), so the TFormat allocation is fine.
    private string MpcFullNote => LF("ms.st.full", Inv(MpMaxCopies));
    private string MpcFailSub => L("ms.clone.failSub");

    private void InitMpClone()
    {
        _mpcWindow = RegisterWindow("photostudio.motionstudio.cloneplayer", _loc.T("ms.clone.title"), 29, BuildCloneRoot(), MpcW, MpInWorld);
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
            MpcSetFind(MpcFindState.Error);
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
        MpcSetFind(MpcFindState.Searching);
    }

    // GhostLua's answer. cd = the game's search cooldown (Found / NoneFound) or the seconds still to wait (Cooldown).
    private void MpcSearchDone(MpcFind kind, float cd)
    {
        if (cd > 0f) _mpcCdUntil = MpNow + cd;
        switch (kind)
        {
            case MpcFind.Found:     MpcSetFind(MpcFindState.Found, _mpMatches.Count); break;
            case MpcFind.NoneFound: MpcSetFind(MpcFindState.NoneFound); break;
            case MpcFind.Cooldown:  MpcSetFind(MpcFindState.Cooldown); break;
            default:                MpcSetFind(MpcFindState.Error); break;
        }
        _mpcScrollReset = true;
        MpcUiTick();
    }

    private void MpcSetFind(MpcFindState state, int n = 0)
    {
        _mpcFind = state;
        _mpcFindN = n;
        _mpcFindGen = -1;   // rebuild the texts now
        MpcBuildFind();
    }

    // Search state → panel message + header line (cold: a state change, or a language switch seen by MpcUiTick).
    private void MpcBuildFind()
    {
        if (_mpcFindGen == _msLangGen) return;
        _mpcFindGen = _msLangGen;
        string q = _mpcAsked;
        _mpcFindTone = 0;
        switch (_mpcFind)
        {
            case MpcFindState.Searching:
                _mpcMsg = L("ms.clone.searching"); _mpcFindNote = LF("ms.clone.searchingFor", q); break;
            case MpcFindState.Found:
                _mpcMsg = "";
                _mpcFindNote = _mpcFindN == 1 ? LF("ms.clone.found1", q) : LF("ms.clone.foundN", Inv(_mpcFindN), q);
                break;
            case MpcFindState.NoneFound:
                _mpcMsg = _mpcFindNote = LF("ms.clone.none", q); break;
            case MpcFindState.Cooldown:
                _mpcMsg = L("ms.clone.empty"); _mpcFindNote = L("ms.clone.tooSoon"); break;
            case MpcFindState.Error:
                _mpcMsg = _mpcFindNote = L("ms.clone.failed"); _mpcFindTone = 2; break;
            default:
                _mpcMsg = L("ms.clone.empty"); _mpcFindNote = L("ms.clone.idle"); break;
        }
    }

    // The add finished: row flashes ~1 s, "Added as Copy N" on it and in the header ~3 s (texts built by MpcUiTick).
    private void MpcAdded(MpMatch m, int slot)
    {
        MsRestoreDone(m, slot);   // a saved song re-fetching this player: its dance / place now (.SongRestore.cs)
        _mpcDoneFor = m;
        _mpcDoneSlot = slot;
        _mpcDoneAt = MpNow;
        _mpcDoneGen = -1;
        _mpcFailFor = null;
        MpcUiTick();
    }

    private void MpcFailed(MpMatch m)
    {
        MsRestoreDone(m, -1);
        _mpcFailFor = m;
        _mpcFailGen = -1;
        MpcUiTick();
    }

    // ── 4 Hz while shown (and on every state change): header line + countdown label ──────────────────────────────
    private void MpcUiTick()
    {
        int left = MpNow < _mpcCdUntil ? (int)MathF.Ceiling(_mpcCdUntil - MpNow) : 0;
        if (left != _mpcWaitN || _mpcWaitGen != _msLangGen)
        {
            _mpcWaitN = left;
            _mpcWaitGen = _msLangGen;
            _mpcWaitLabel = left > 0 ? LF("ms.clone.wait", Inv(left)) : L("ms.clone.searchBtn");
        }
        MpcBuildFind();   // a no-op unless the language changed
        if (_mpcDoneFor != null && _mpcDoneGen != _msLangGen)
        {
            _mpcDoneGen = _msLangGen;
            string copy = MpSlotName(_mpcDoneSlot);
            _mpcDoneSub = LF("ms.clone.addedAs", copy);
            _mpcDoneNote = LF("ms.clone.added", _mpcDoneFor.Name, copy);
        }
        if (_mpcFailFor != null && _mpcFailGen != _msLangGen)
        {
            _mpcFailGen = _msLangGen;
            _mpcFailNote = LF("ms.clone.failNote", _mpcFailFor.Name);
        }
        string s;
        int tone = 0;
        var job = _mpCloneJob;
        if (_mpcDoneFor != null && MpNow - _mpcDoneAt < MpcAddedNoteSec) { s = _mpcDoneNote; tone = 1; }
        else if (job != null)
        {
            if (!ReferenceEquals(_mpcLoadingFor, job) || _mpcLoadingGen != _msLangGen)
            {
                _mpcLoadingFor = job;
                _mpcLoadingGen = _msLangGen;
                _mpcLoadingNote = LF("ms.clone.loading", job.Match.Name);
            }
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
        return _mpcIconPicked = CachedPng("clone-" + MpIconFiles[pick] + ".png") ?? _mpcIconPicked;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Fixed height in every state: the MATCHES list and its message box are the same height, the Search pill keeps 70 px.
    private HudElement BuildCloneRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(AccentIconBox(MpcIconPng, ToolIconSize, ToolGlyphSize), () => L("ms.clone.title"),
            new TextElement(() => _mpcStatus, Color: () => MpcStatusColor(), NoWrap: true) { Ellipsize = true }),
        SectionPanel(() => L("ms.clone.search"), () => L("ms.clone.searchHint"),
            new RowElement(new HudElement[]
            {
                new CellElement(new InputElement(() => _mpcQuery, s => { _mpcQuery = s ?? ""; MpcSearch(); }, MpcInputW,
                    s => _mpcQuery = s ?? "") { SingleLine = true, AutoFocus = true }, Width: MpcInputW),
                new CellElement(new ConditionalElement(() => MpcCanSearch,
                    MpcTightPill(() => L("ms.clone.searchBtn"), PrimaryFill, PrimaryText, MpcSearch, MpcSearchW),
                    MpcTightRecessed(() => MpNow < _mpcCdUntil ? _mpcWaitLabel : L("ms.clone.searchBtn"), PanelColor, MpcSearchW)),
                    Width: MpcSearchW),
            }, Gap: MpRowGap)),
        SectionPanel(() => L("ms.clone.matches"), () => L("ms.clone.matchesHint"), MpcMatchesBody()),   // MotionStudio.CloneRows.cs
    }, Gap: 8f);

    // A pill whose label box is the whole width minus the selectable's own inset (no PillPadX struts): the 70 px Search
    // pill has to hold "Wait 10 s". Same 28 px height and r13 as every house pill; the recessed twin measures the same.
    private static HudElement MpcTightLabel(Func<string> label, Func<ColorRgba> text, float w) => new RowElement(new HudElement[]
    {
        new SpacerElement(0f, PillStrutHeight),
        new TextElement(label, Color: () => text(), Width: w - 2f * SelectablePadX, Align: TextAlign.Center, NoWrap: true,
            FontSize: 13) { Bold = true, CenterCaps = true, Ellipsize = true },   // a long "Wait N s" / "Search" translation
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
