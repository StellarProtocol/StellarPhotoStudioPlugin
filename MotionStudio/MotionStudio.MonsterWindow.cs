using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Add monster" child window (experiment.addmonster) — approved addendum ADD MONSTER 2026-11-30
// (_scratch\prototypes\motion-player-add-monster.html). Built like the Clone player window (.CloneWindow.cs): 400 px,
// opened from the STAGE "Add monster…" pill centred on the Motion Player and in front (WindowCenterer.OpenCentred):
//   ToolHeader  40 px accent tile + pre-drawn monster glyph (tools/icons/gen-motionstudio-icons.py), "Add monster", status
//               + amber "EXPERIMENTAL" chip; status: muted "Many monsters dance only partly or not at all" when idle /
//               "855 monsters · N tried" while an add runs / "Added <name> as Copy N" green ~3 s / "Stage is full (20) · …"
//   SEARCH      "only you see the monster": text input (placeholder "monster name", filters as you type), chips All /
//               Dances, right muted "N match" (search or Dances on) / "855 monsters"; 3rd row "Beasts" · segmented
//               [Stand up | Four legs] · round "?" (addendum BEAST POSE SWITCH, prototype motion-player-beast-toggle.html)
//   MONSTERS    "green = dances well": 40 px rows (MotionStudio.MonsterRows.cs), 5 rows of height, scrolls past 5.
// Data + tags: .MonsterList.cs. The add itself = the `mpmon` job (.Monster.cs), one path for both.
//
// Performance: no per-frame work. The status line is rebuilt by the 4 Hz probe poll only while the window is shown and
// only when what it shows changes; counts are rebuilt on filter change; every Func returns cached strings. The list is
// built once, lazily, on the first open (.MonsterList.cs).
// Localized (ms.mon.*): feedback keeps WHAT happened (body, slot, kind of failure); composed lines are rebuilt when that
// changes or the language does (_msLangGen, checked by the 4 Hz MpmUiTick). Chips use catalog keys (MpmKeyChip).
internal sealed partial class MotionStudio
{
    private const float MpmW = 400f;
    private const float MpmInnerW = MpmW - 24f - 20f;   // 356: window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding
    // Widened for translations (th / fil / id run ~1.3–1.6× English): Add 58 → 72 ("Tambah", "Idagdag" ≈ 50 px of bold 13
    // + 24), All 60 → 64 ("Semua", "Lahat"), Dances 84 → 96 ("Bisa menari", "Sumasayaw"). Chip labels also ellipsize.
    private const float MpmAddW = 72f, MpmChipAllW = 64f, MpmChipDancesW = 96f;
    private const float MpmAddedFlashSec = 1f, MpmAddedNoteSec = 3f;

    // SEARCH 3rd row (addendum BEAST POSE SWITCH): "Beasts" · [Stand up | Four legs] · gap · "?". Drives the SAME
    // persisted setting as the `mpbeast` probe (MpBeastSet, .Beast.cs); applies at the next Play all.
    // Options 94 px outer each (76 label box + 2 × SegPadX; the prototype's 66 fits English only — "Empat kaki",
    // "Apat na paa" need ~75) → track 194. Label 52 → 64 → 80 (fil "Mga hayop"). 80 + 194 + 24 + gaps fits 356.
    private const float MpmBeastLabelW = 80f;   // R10: "Mga hayop" (fil) ≈ 68 px; the row still leaves ~34 px of flex
    private const int   MpmBeastHelpId = 4;   // the shared help popover's id (.FixesTip.cs)
    private static readonly string[] MpmBeastOptions = { "ms.mon.beast.stand", "ms.mon.beast.four" };   // catalog keys
    private static readonly float[]  MpmBeastLabelWs = { 76f, 76f };

    private IWindowControl? _mpmWindow;
    private WindowCenterer _mpmCenterer = null!;

    private string _mpmQuery = "";
    private bool _mpmDancesOnly;

    private string _mpmStatus = "", _mpmIdleNote = "", _mpmCountText = "";
    private int _mpmTone;                       // 0 muted · 1 green · 2 red

    // Row feedback, keyed by ModelID (a refilter / scroll never moves it to another row).
    private int _mpmDoneFor, _mpmCantFor, _mpmFailFor;
    private float _mpmDoneAt = -100f;
    private string _mpmDoneSub = "", _mpmDoneNote = "", _mpmDoneName = "";
    private int _mpmDoneSlot, _mpmDoneGen = -1, _mpmCountGen = -1;
    private bool _mpmCantClassic;               // the red line for _mpmCantFor: classic (non-ECS) model vs no arms / legs

    private string MpmLoadingNote => L("ms.mon.loadingList");
    private string MpmUnavailNote => L("ms.mon.unavailable");
    private string MpmCantSubText => L(_mpmCantClassic ? "ms.mon.cantClassic" : "ms.mon.cantSub");
    private string MpmFailSub => L("ms.mon.failSub");

    private void InitMpMonster()
    {
        MpmLoadTags();   // config only — the table walk waits for the first open
        _mpmWindow = RegisterWindow("photostudio.motionstudio.addmonster", _loc.T("ms.mon.title"), 32, BuildMonsterRoot(), MpmW, MpInWorld);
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
        _mpmDoneFor = b.ModelId;
        _mpmDoneName = b.Name;
        _mpmDoneSlot = slot;
        _mpmDoneAt = MpNow;
        _mpmDoneGen = -1;   // texts built by MpmUiTick
        MpmUiTick();
    }

    // classic = a non-ECS model ("can't be animated"), else no arms or legs.
    private void MpmCantDance(MpmBody b, bool classic = false) { _mpmCantFor = b.ModelId; _mpmCantClassic = classic; MpmUiTick(); }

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
        MpmBuildCounts();
        MpmUiTick();
    }

    private void MpmBuildCounts()
    {
        _mpmCountGen = _msLangGen;
        int total = _mpmAll?.Count ?? 0;
        string monsters = total == 1 ? LF("ms.mon.count1", Inv(total)) : LF("ms.mon.countN", Inv(total));
        bool filtered = _mpmQuery.Trim().Length > 0 || _mpmDancesOnly;
        _mpmCountText = _mpmAll == null ? "" : filtered ? LF("ms.mon.matches", Inv(_mpmView.Count)) : monsters;
        _mpmIdleNote = LF("ms.mon.idle", monsters, Inv(_mpmTried));
    }

    // ── 4 Hz while shown (and on every state change): the header line ────────────────────────────────────────────
    private void MpmUiTick()
    {
        if (_mpmCountGen != _msLangGen) MpmBuildCounts();   // a language switch (cold)
        if (_mpmDoneFor != 0 && _mpmDoneGen != _msLangGen)
        {
            _mpmDoneGen = _msLangGen;
            string copy = MpSlotName(_mpmDoneSlot);
            _mpmDoneSub = LF("ms.mon.addedAs", copy);
            _mpmDoneNote = LF("ms.mon.added", _mpmDoneName, copy);
        }
        string s;
        int tone = 0;
        if (_mpmAll == null) { s = _mpmBuildFailed ? MpmUnavailNote : MpmLoadingNote; tone = _mpmBuildFailed ? 2 : 0; }
        else if (_mpmDoneFor != 0 && MpNow - _mpmDoneAt < MpmAddedNoteSec) { s = _mpmDoneNote; tone = 1; }
        else if (MpStageUsed >= MpMaxCopies) s = MpcFullNote;   // same line as Clone player / the Motion Player header
        // Nothing in progress: the muted "many monsters dance only partly" hint (addendum EXPERIMENTAL 2026-12-02);
        // while an add runs, the counts line as before.
        else s = MpMonBusy ? _mpmIdleNote : L("ms.mon.hintPartly");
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
        MpmHeader(),
        SectionPanel(() => L("ms.mon.search"), () => L("ms.mon.searchHint"),
            new RowElement(new HudElement[]
            {
                new CellElement(new InputElement(() => _mpmQuery, MpmSetQuery, MpmInnerW, MpmSetQuery)
                    { SingleLine = true, AutoFocus = true, Placeholder = () => L("ms.mon.placeholder") }, Width: MpmInnerW),
            }, Gap: 0.01f),
            new RowElement(new HudElement[]
            {
                MpmKeyChip("ms.mon.all", MpmChipAllW, () => !_mpmDancesOnly, () => MpmSetDances(false)),
                MpmKeyChip("ms.mon.dances", MpmChipDancesW, () => _mpmDancesOnly, () => MpmSetDances(true)),
                new SpacerElement(0f),   // flexible: the count sits at the right edge
                new TextElement(() => _mpmCountText, Color: () => MutedColor(), NoWrap: true),
            }, Gap: MpRowGap),
            new RowElement(new HudElement[]
            {
                new CellElement(new TextElement(() => L("ms.mon.beast.label"), Color: () => MutedColor(), NoWrap: true)
                    { Ellipsize = true }, Width: MpmBeastLabelW),
                Segmented(MpmBeastOptions, MpmBeastLabelWs, () => _mpBeastFour ? 1 : 0, k => MpBeastSet(k == 1)),
                new SpacerElement(0f),   // flexible: the "?" sits at the right edge
                MpfHelpButton(MpmBeastHelpId, "ms.mon.beast.label", "ms.mon.beast.helpSub", "ms.mon.beast.help"),   // .FixesTip.cs
            }, Gap: MpRowGap)),
        SectionPanel(() => L("ms.mon.monsters"), () => L("ms.mon.monstersHint"), MpmListBody()),   // MotionStudio.MonsterRows.cs
    }, Gap: 8f);

    // ToolHeader (Style.cs) with an amber "EXPERIMENTAL" chip right of the title (addendum 2026-12-02). Always shown, so the
    // title never moves between states. Chip: 20 px high (strut, no vertical padding), r9 (side/2 − 1), bold 11, theme-live
    // Caution — label in Caution (contrast-checked) on Caution@0.18 over the window background (the header sits on the
    // window, not on a SectionPanel). It hugs its label (MaxWidth only guards the parent-cap collapse), so CJK stays short.
    private const float MpmExpChipH = 20f;

    private ColorRgba MpmExpFill() => Over(MsCaution() with { A = 0.18f }, Menu.MenuBackground);

    private HudElement MpmHeader() => new RowElement(new HudElement[]
    {
        AccentIconBox(MpmIconPng, ToolIconSize, ToolGlyphSize),
        new ColumnElement(new HudElement[]
        {
            new RowElement(new HudElement[]
            {
                new TextElement(() => L("ms.mon.title"), Color: () => TextColor(), Emphasis: true, NoWrap: true),
                new BubbleElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, MpmExpChipH),   // height strut
                    new TextElement(() => L("ms.mon.experimental"), Color: () => MsRateAmber(MpmExpFill()), NoWrap: true,
                        FontSize: 11) { Bold = true, CenterCaps = true },
                }, Gap: 0.01f))
                {
                    FillColorFn = () => MpmExpFill(), CornerRadius = RoundRadius(MpmExpChipH), PaddingX = 7f, PaddingY = 0f,
                    MaxWidth = 140f,
                },
            }, Gap: 6f),
            new TextElement(() => _mpmStatus, Color: () => MpmStatusColor(), NoWrap: true) { Ellipsize = true },
        }, Gap: 2f),
    }, Gap: 10f);

    // TabChip (Style.cs) with a catalog KEY: the label is resolved at draw time (live language switch) and ellipsized in
    // its fixed cell. Same two-pill on/off swap and colours as TabChip.
    private HudElement MpmKeyChip(string key, float width, Func<bool> on, Action onClick) => new ConditionalElement(on,
        ChipPill(new TextElement(() => L(key), Align: TextAlign.Center, NoWrap: true,
                     Color: () => EnsureContrast(Menu.MenuAccent, Over(Menu.MenuAccent with { A = 0.25f }, PanelColor()), 3f))
                 { Bold = true, CenterCaps = true, Ellipsize = true },
                 () => Over(Menu.MenuAccent with { A = 0.25f }, PanelColor()), width, onClick),
        ChipPill(new TextElement(() => L(key), Color: () => MutedColor(), Align: TextAlign.Center, NoWrap: true)
                 { CenterCaps = true, Ellipsize = true },
                 () => MutedColor() with { A = 0.15f }, width, onClick));
}
