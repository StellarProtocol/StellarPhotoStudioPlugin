using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Clone player" child window (experiment.cloneplayer) — approved addendum CLONE PLAYER 2026-11-18
// (_scratch\prototypes\motion-player-clone-player.html). 440 px, opened from the STAGE "Add player…" pill centred on the
// Motion Studio and in front (WindowCenterer.OpenCentred, house rule):
//   ToolHeader   40 px accent tile + pre-drawn "clone" glyph (tools/icons/gen-motionstudio-icons.py), "Clone player", status
//   SEARCH       "name or UID · only you see the copy": text input (Enter searches) + Primary "Search" pill (84 px;
//                recessed "Wait N s" while the game's name-search cooldown runs, which a UID skips; recessed while a search
//                is out)
//   MATCHES      "names can repeat: check UID": 40 px rows (bold name over muted "UID <showId> · <class> · Lv <n>") +
//                72 px "Add" (Primary on every row) — MotionStudio.CloneRows.cs. 5 rows of height, scrolls
//                past 5; an empty / searching / nothing-found message fills the same height.
// States: empty · searching · nothing found · cooldown · adding ("…") · added (row green ~1 s, "Added as Copy N", header
// ~3 s) · stage full (Add recessed + header) · failed (red sub-line). The add itself: MotionStudio.Summon.cs.
// Search = the framework's ISummons.Search (fw 2.38.0: name, or a UID looked up directly; matches + portraits + the game's
// shared search cooldown — Framework-Summon-Service.md); this window keeps only its own look and texts.
// Localized (ms.clone.*): the search / add state is kept as WHAT happened (kind, query, count, match, slot) and its texts
// are rebuilt only when that state or the language (_msLangGen) changes, so a language switch relabels a message on screen.
//
// Performance: the window has no per-frame work. The status line and the countdown label are rebuilt by the 4 Hz probe poll
// only while the window is shown and only when what they show changes; every row Func hands back cached strings.
internal sealed partial class MotionStudio
{
    private enum MpcFindState { Idle, Searching, Found, NoneFound, Cooldown, Error }

    private const float MpcW = 440f;   // 400 → 440 with PS Summon player (user 2026-12-02): long names + UID line
    private const float MpcInnerW = MpcW - 24f - 20f;   // 396: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    // Search pill 70 → 84: "Wait 10 s" / "Search" run ~1.3–1.6× longer in th / fil / id ("Maghanap", "Tunggu 10 d").
    // Add 58 → 72: "Tambah" / "Idagdag" / "เพิ่ม" need ~50 px of bold-13 label (house pill = label + 24).
    private const float MpcSearchW = 84f, MpcAddW = 72f;
    private const float MpcInputW = MpcInnerW - MpcSearchW - MpRowGap;   // 304
    private const float MpcAddedFlashSec = 1f, MpcAddedNoteSec = 3f;

    private IWindowControl? _mpcWindow;
    private WindowCenterer _mpcCenterer = null!;

    private string _mpcQuery = "", _mpcAsked = "";
    private ISummonSearch? _mpcSearch;         // the last search (its Matches are the MATCHES rows)
    private Action _mpcOnSearch = null!;
    private int _mpcWaitN = -1, _mpcWaitGen = -1;   // whole seconds of the game's search cooldown shown on the pill
    private string _mpcWaitLabel = "";
    // Search state (what happened) → _mpcMsg (MATCHES panel while there are no rows) + _mpcFindNote (header line), rebuilt
    // by MpcBuildFind only when the state or the language changes.
    private MpcFindState _mpcFind;
    private int _mpcFindN, _mpcFindGen = -1;
    private string _mpcMsg = "", _mpcFindNote = "";
    private int _mpcFindTone;

    private string _mpcStatus = "";
    private int _mpcTone;                      // 0 muted · 1 green · 2 red

    private SummonMatch? _mpcDoneFor, _mpcFailFor;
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
        _mpcOnSearch = MpcOnSearchChanged;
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
    private static readonly IReadOnlyList<SummonMatch> MpcNoMatches = Array.Empty<SummonMatch>();

    // The rows: the last search's matches once Found (the same list instance until the next search — no allocation).
    private IReadOnlyList<SummonMatch> MpcMatches => _mpcSearch is { State: SummonSearchState.Found } s ? s.Matches : MpcNoMatches;

    // SearchCooldown = the game's shared friend-search cooldown (no game read, fine per frame). A UID skips it (the fw looks
    // it up directly — SummonQuery.cs); _mpcQueryUid is cached per text change.
    private bool _mpcQueryUid;
    private bool MpcCanSearch => _mpcSearch is not { State: SummonSearchState.Searching } &&
                                 (_mpcQueryUid || _services.Summons.SearchCooldown <= 0f);

    private void MpcSetQuery(string? s)
    {
        _mpcQuery = s ?? "";
        _mpcQueryUid = SummonQuery.IsUid(_mpcQuery);
    }
    private bool MpcCanAdd => _mpcAdd == null && !MpMonBusy && MpStageUsed < MpMaxCopies && _mpState != MpState.Loading &&
                              MpInWorld() && _services.Summons.IsAvailable;

    private void MpcSearch()
    {
        string q = _mpcQuery.Trim();
        if (q.Length == 0 || !MpcCanSearch) return;
        MpcDetachSearch();
        _mpcAsked = q;
        _mpcFailFor = null;
        _mpcScrollReset = true;
        var s = _services.Summons.Search(q);
        if (s == null) { MpStageLog($"search '{q}': not available right now"); MpcSetFind(MpcFindState.Error); return; }
        _mpcSearch = s;
        s.Changed += _mpcOnSearch;
        MpcSetFind(MpcFindState.Searching);
        MpcOnSearchChanged();   // a cooldown refusal is answered at once (no Changed follows)
    }

    // The search answered (once) — or was born answered.
    private void MpcOnSearchChanged()
    {
        var s = _mpcSearch;
        if (s == null || s.State == SummonSearchState.Searching) return;
        s.Changed -= _mpcOnSearch;
        switch (s.State)
        {
            case SummonSearchState.Found:     MpcSetFind(MpcFindState.Found, s.Matches.Count); break;
            case SummonSearchState.NoneFound: MpcSetFind(MpcFindState.NoneFound); break;
            case SummonSearchState.Cooldown:  MpcSetFind(MpcFindState.Cooldown); break;
            default:
                MpStageLog($"search '{s.Text}': failed (no answer / server error)");
                MpcSetFind(MpcFindState.Error);
                break;
        }
        _mpcScrollReset = true;
        MpcUiTick();
    }

    private void MpcDetachSearch()
    {
        if (_mpcSearch != null) _mpcSearch.Changed -= _mpcOnSearch;
        _mpcSearch = null;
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
    private void MpcAdded(SummonMatch m, int slot)
    {
        _mpcDoneFor = m;
        _mpcDoneSlot = slot;
        _mpcDoneAt = MpNow;
        _mpcDoneGen = -1;
        _mpcFailFor = null;
        MpcUiTick();
    }

    private void MpcFailed(SummonMatch m)
    {
        _mpcFailFor = m;
        _mpcFailGen = -1;
        MpcUiTick();
    }

    // ── 4 Hz while shown (and on every state change): header line + countdown label ──────────────────────────────
    private void MpcUiTick()
    {
        float cd = _services.Summons.SearchCooldown;
        int left = cd > 0f ? (int)MathF.Ceiling(cd) : 0;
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
        var job = _mpcAdd;
        if (_mpcDoneFor != null && MpNow - _mpcDoneAt < MpcAddedNoteSec) { s = _mpcDoneNote; tone = 1; }
        else if (job != null)
        {
            if (!ReferenceEquals(_mpcLoadingFor, job) || _mpcLoadingGen != _msLangGen)
            {
                _mpcLoadingFor = job;
                _mpcLoadingGen = _msLangGen;
                _mpcLoadingNote = LF("ms.clone.loading", job.Name);
            }
            s = _mpcLoadingNote;
        }
        else if (MpStageUsed >= MpMaxCopies) s = MpcFullNote;
        else if (_mpcFailFor != null) { s = _mpcFailNote; tone = 2; }
        else { s = _mpcFindNote; tone = _mpcFindTone; }
        _mpcStatus = s;
        _mpcTone = tone;
    }

    private MsSumAdd? _mpcLoadingFor;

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
                new CellElement(new InputElement(() => _mpcQuery, s => { MpcSetQuery(s); MpcSearch(); }, MpcInputW,
                    MpcSetQuery) { SingleLine = true, AutoFocus = true }, Width: MpcInputW),
                new CellElement(new ConditionalElement(() => MpcCanSearch,
                    MpcTightPill(() => L("ms.clone.searchBtn"), PrimaryFill, PrimaryText, MpcSearch, MpcSearchW),
                    MpcTightRecessed(() => _mpcWaitN > 0 ? _mpcWaitLabel : L("ms.clone.searchBtn"), PanelColor, MpcSearchW)),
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
