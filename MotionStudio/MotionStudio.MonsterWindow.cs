using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Add monster" child window (experiment.addmonster) — approved addendum ADD MONSTER 2026-11-30
// (_scratch\prototypes\motion-player-add-monster.html). Built like the Clone player window (.CloneWindow.cs): 400 px,
// opened from the STAGE "Add monster…" pill centred on the Motion Player and in front (WindowCenterer.OpenCentred):
//   ToolHeader  40 px accent tile + pre-drawn diamond glyph (tools/icons/gen-monster-icon.py), "Add monster", status
//               "855 monsters · N tried" / "✓ Added <name> as Copy N" green ~3 s / "Stage is full (20) · remove a copy first"
//   SEARCH      "only you see the monster": text input (placeholder "monster name", filters as you type), chips All /
//               Dances, right muted "N match" (search or Dances on) / "855 monsters"; 3rd row "Beasts" · segmented
//               [Stand up | Four legs] · round "?" (addendum BEAST POSE SWITCH, prototype motion-player-beast-toggle.html)
//   MONSTERS    "green = dances well": 40 px rows (MotionStudio.MonsterRows.cs), 5 rows of height, scrolls past 5.
// Data + tags: .MonsterList.cs. The add itself = the `mpmon` job (.Monster.cs), one path for both.
//
// Performance: no per-frame work. The status line is rebuilt by the 4 Hz probe poll only while the window is shown and
// only when what it shows changes; counts are rebuilt on filter change; every Func returns cached strings. The list is
// built once, lazily, on the first open (.MonsterList.cs).
internal sealed partial class MotionStudio
{
    private const float MpmW = 400f;
    private const float MpmInnerW = MpmW - 24f - 20f;   // 356: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    private const float MpmAddW = 58f, MpmChipAllW = 60f, MpmChipDancesW = 84f;
    private const float MpmAddedFlashSec = 1f, MpmAddedNoteSec = 3f;

    // SEARCH 3rd row (addendum BEAST POSE SWITCH): "Beasts" · [Stand up | Four legs] · gap · "?". Drives the SAME
    // persisted setting as the `mpbeast` probe (MpBeastSet, .Beast.cs); applies at the next Play all.
    // Options 84 px outer each like the prototype (66 label box + 2 × SegPadX) → track 174.
    private const float MpmBeastLabelW = 52f;
    private const int   MpmBeastHelpId = 4;   // the shared help popover's id (.FixesTip.cs)
    private static readonly string[] MpmBeastOptions = { "Stand up", "Four legs" };
    private static readonly float[]  MpmBeastLabelWs = { 66f, 66f };
    private const string MpmBeastHelp = "Stand up: beasts rise onto their back legs and dance like a person. Four legs: they " +
                                        "stay on all fours; their back legs follow the dancer's legs, front legs follow the arms. " +
                                        "Changes apply at the next Play all.";

    private IWindowControl? _mpmWindow;
    private WindowCenterer _mpmCenterer = null!;

    private string _mpmQuery = "";
    private bool _mpmDancesOnly;

    private string _mpmStatus = "", _mpmIdleNote = "", _mpmCountText = "";
    private int _mpmTone;                       // 0 muted · 1 green · 2 red

    // Row feedback, keyed by ModelID (a refilter / scroll never moves it to another row).
    private int _mpmDoneFor, _mpmCantFor, _mpmFailFor;
    private float _mpmDoneAt = -100f;
    private string _mpmDoneSub = "", _mpmDoneNote = "";

    private const string MpmLoadingNote = "Loading the monster list…";
    private const string MpmUnavailNote = "The monster list isn't available yet · try again";
    private const string MpmCantSub     = "Can't dance · it has no arms or legs";
    private const string MpmClassicSub  = "Can't dance · this monster can't be animated";   // classic (non-ECS) model
    private string _mpmCantSub = MpmCantSub;    // the red line's wording for _mpmCantFor
    private const string MpmFailSub     = "Couldn't load this monster · try again";

    private void InitMpMonster()
    {
        MpmLoadTags();   // config only — the table walk waits for the first open
        _mpmWindow = RegisterWindow("photostudio.motionstudio.addmonster", "Add monster", 32, BuildMonsterRoot(), MpmW, MpInWorld);
        _mpmCenterer = new WindowCenterer(_services.Framework, _mpmWindow, WindowCenterer.CentreOf(_mpWindow));
    }

    // STAGE "Add monster…": build the list on the first open, then show → front → centre on the Motion Player (house open).
    private void OpenAddMonster()
    {
        MpmEnsureBuilt();
        MpmUiTick();
        _mpmCenterer.OpenCentred();
    }

    private void CloseAddMonster()
    {
        try { _mpmCenterer?.Stop(); } catch { }
        MpfCloseTipOf(MpmBeastHelpId, MpmBeastHelpId);   // the help popover, if it shows Beasts
        _mpmWindow?.SetVisible(false);
    }

    private void DisposeMpMonster()
    {
        MpmBuildStop();
        _mpmBuild = null;
        CloseAddMonster();
    }

    // ── state ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // One add at a time across Clone player and Add monster; the add holds a stage slot from the click on (MpStageUsed).
    private bool MpmCanAdd => !MpMonBusy && _mpCloneJob == null && _mpFetchOwner == MpFetchOwner.None &&
                              MpStageUsed < MpMaxCopies && _mpState != MpState.Loading && MpInWorld();

    private void MpmAdd(MpmBody b)
    {
        if (!MpmCanAdd || MpmTagOf(b.ModelId) == MpmTag.Cant) return;
        if (_mpMon != null) MpMonClear("replaced by Add monster");   // an `mpmon` probe model left standing
        _mpmFailFor = _mpmCantFor = 0;
        _mpErr = "";
        // null with the Can't dance line set = a classic (non-ECS) model, already answered — not a load failure.
        if (MpMonStart(b.ModelId, null, lua: false, force: false, b.Name, b) == null)
        {
            if (_mpmCantFor != b.ModelId) MpmFailed(b);
            return;
        }
        MpmUiTick();
    }

    // The job's answers (.Monster.cs).
    private void MpmAdded(MpmBody b, int slot)
    {
        string copy = MpSlotNames[slot];
        _mpmDoneFor = b.ModelId;
        _mpmDoneAt = MpNow;
        _mpmDoneSub = "✓ Added as " + copy;
        _mpmDoneNote = $"✓ Added {b.Name} as {copy}";
        MpmUiTick();
    }

    private void MpmCantDance(MpmBody b, string sub = MpmCantSub) { _mpmCantFor = b.ModelId; _mpmCantSub = sub; MpmUiTick(); }

    private void MpmFailed(MpmBody b) { _mpmFailFor = b.ModelId; MpmUiTick(); }

    private void MpmSetQuery(string? s)
    {
        s ??= "";
        if (s == _mpmQuery) return;
        _mpmQuery = s;
        _mpmCantFor = _mpmFailFor = 0;   // like a new search in Clone player: the red line goes, the grey tag stays
        MpmRefilter();
    }

    private void MpmSetDances(bool on)
    {
        if (on == _mpmDancesOnly) return;
        _mpmDancesOnly = on;
        _mpmCantFor = _mpmFailFor = 0;
        MpmRefilter();
    }

    // Counts changed (filter / learned tag / build): the SEARCH count and the idle header line.
    private void MpmCountsChanged()
    {
        var inv = CultureInfo.InvariantCulture;
        int total = _mpmAll?.Count ?? 0;
        string monsters = total.ToString(inv) + (total == 1 ? " monster" : " monsters");
        bool filtered = _mpmQuery.Trim().Length > 0 || _mpmDancesOnly;
        _mpmCountText = _mpmAll == null ? "" : filtered ? _mpmView.Count.ToString(inv) + " match" : monsters;
        _mpmIdleNote = monsters + " · " + _mpmTried.ToString(inv) + " tried";
        MpmUiTick();
    }

    // ── 4 Hz while shown (and on every state change): the header line ────────────────────────────────────────────
    private void MpmUiTick()
    {
        string s;
        int tone = 0;
        if (_mpmAll == null) { s = _mpmBuildFailed ? MpmUnavailNote : MpmLoadingNote; tone = _mpmBuildFailed ? 2 : 0; }
        else if (_mpmDoneFor != 0 && MpNow - _mpmDoneAt < MpmAddedNoteSec) { s = _mpmDoneNote; tone = 1; }
        else if (MpStageUsed >= MpMaxCopies) s = MpcFullNote;   // same line as Clone player / the Motion Player header
        else s = _mpmIdleNote;
        _mpmStatus = s;
        _mpmTone = tone;
    }

    private ColorRgba MpmStatusColor() => _mpmTone switch { 1 => StatusOn, 2 => ErrorText, _ => MutedColor() };

    // ── header art: the pre-drawn diamond for the live canvas scale (same picker as the Motion Player's) ──────────────
    private float _mpmIconScale = -1f;
    private byte[]? _mpmIconPicked;

    private byte[]? MpmIconPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpmIconScale && _mpmIconPicked != null) return _mpmIconPicked;
        _mpmIconScale = scale;
        float want = ToolGlyphSize * scale;
        int pick = MpIconSizes.Length - 1;
        for (int i = 0; i < MpIconSizes.Length; i++) if (MpIconSizes[i] >= want - 0.05f) { pick = i; break; }
        return _mpmIconPicked = CachedPng("monster-" + MpIconFiles[pick] + ".png") ?? _mpmIconPicked;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Fixed height in every state: the MONSTERS list and its message box are the same height.
    private HudElement BuildMonsterRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(AccentIconBox(MpmIconPng, ToolIconSize, ToolGlyphSize), "Add monster",
            new TextElement(() => _mpmStatus, Color: () => MpmStatusColor(), NoWrap: true) { Ellipsize = true }),
        SectionPanel(() => "Search", () => "only you see the monster",
            new RowElement(new HudElement[]
            {
                new CellElement(new InputElement(() => _mpmQuery, MpmSetQuery, MpmInnerW, MpmSetQuery)
                    { SingleLine = true, AutoFocus = true, Placeholder = () => "monster name" }, Width: MpmInnerW),
            }, Gap: 0.01f),
            new RowElement(new HudElement[]
            {
                TabChip("All", MpmChipAllW, () => !_mpmDancesOnly, () => MpmSetDances(false)),
                TabChip("Dances", MpmChipDancesW, () => _mpmDancesOnly, () => MpmSetDances(true)),
                new SpacerElement(0f),   // flexible: the count sits at the right edge
                new TextElement(() => _mpmCountText, Color: () => MutedColor(), NoWrap: true),
            }, Gap: MpRowGap),
            new RowElement(new HudElement[]
            {
                new CellElement(new TextElement(() => "Beasts", Color: () => MutedColor(), NoWrap: true), Width: MpmBeastLabelW),
                Segmented(MpmBeastOptions, MpmBeastLabelWs, () => _mpBeastFour ? 1 : 0, k => MpBeastSet(k == 1)),
                new SpacerElement(0f),   // flexible: the "?" sits at the right edge
                MpfHelpButton(MpmBeastHelpId, "Beasts", "SEARCH · HELP", MpmBeastHelp),   // MotionStudio.FixesTip.cs
            }, Gap: MpRowGap)),
        SectionPanel(() => "Monsters", () => "green = dances well", MpmListBody()),   // MotionStudio.MonsterRows.cs
    }, Gap: 8f);
}
