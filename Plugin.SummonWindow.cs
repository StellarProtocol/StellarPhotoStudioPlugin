using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Summon player" window (approved prototype ps-summon-player.html § 2 — the Motion Studio "Clone player" window's look,
// MotionStudio.CloneWindow.cs / .CloneRows.cs, in Photo Studio's own house kit). 440 px, opened from
// Pose › PERSON "+ Summon" centred on Photo Studio and in front (WindowCenterer.OpenCentred):
//   ToolHeader   40 px accent tile + Motion Studio's pre-drawn "clone" people glyph (Resources/motion/clone-<size>.png —
//                not in the icons/<size>/ index; a second EmbeddedResource of the same file is NETSDK1022), "Summon player",
//                status "N summoned" (or the latest note: Summoning… / Summoned <name> / … is here already / failed)
//   SEARCH       "name or UID · only you see them": input (Enter searches) + Primary "Search" (84 px; recessed "Wait N s"
//                during the game's name-search cooldown, which a UID skips; recessed while a search is out)
//   MATCHES      "names can repeat: check UID": 44 px tiles — 36 px rounded portrait (ISummonSearch.Portrait, a pulsing
//                tile while it loads) · bold name over muted "UID · class · Lv" · 84 px "Summon" (Primary on every
//                row; recessed "…" on the row being summoned, recessed elsewhere meanwhile). 5 rows high, scrolls past 5; an
//                empty / searching / nothing found / cooldown / failed message fills the same height.
// Feedback by match identity: summoned → tile green ~1 s + "Summoned · selected" ~3 s; failed → red sub-line.
// Texts are rebuilt only when what they show (or the language) changes — every row Func hands back cached strings.
public sealed partial class Plugin
{
    private const string SummonWindowId = "photostudio.summon";
    private const float SumW = 440f;   // 400 → 440 (user 2026-12-02): room for long names + "UID · class · Lv"
    private const float SumInnerW = SumW - 24f - 20f;          // 396: window − 2×12 GlassMenu inset − 2×10 panel padding
    private const float SumPillW = 84f;                        // "Wait 10 s" / "Ipatawag" / "Panggil" fit (label 60)
    private const float SumInputW = SumInnerW - SumPillW - RowGap;
    private const float SumRowH = 44f, SumRowGap = 2f, SumRowPitch = SumRowH + SumRowGap;
    private const int SumRows = 5, SumPool = SumRows + 3;
    private const float SumListH = SumRows * SumRowPitch - SumRowGap;   // 228: ends flush with a tile
    private const float SumAvatar = 36f;

    // Cached texts (rebuilt by SumUiTick only when _sumTextKey is dropped, the language or a shown number changes).
    private object? _sumTextKey;
    private int _sumCountShown = -1, _sumWaitN = -1;
    private string _sumStatus = "", _sumMsg = "", _sumWaitLabel = "", _sumDoneSub = "", _sumFailSub = "";
    private int _sumTone;   // 0 muted · 1 green · 2 red

    private int _sumOffset;
    private readonly SummonMatch?[] _sumSubFor = new SummonMatch?[SumPool];
    private readonly object?[] _sumSubKey = new object?[SumPool];
    private readonly string[] _sumSubText = new string[SumPool];
    private readonly UvRect[] _sumAvUv = new UvRect[SumPool];
    private readonly bool[] _sumAvHas = new bool[SumPool];

    private IWindowControl RegisterSummonWindow()
    {
        IWindowControl w = null!;
        w = _services.Windows.Register(new WindowRegistration(
            new WindowSpec(SummonWindowId, T("pz.sum.title"), new WindowRect(2100f, 180f, SumW, 0f),
                WindowCategory.Tools, WindowPanelStyle.GlassMenu)
            {
                StartVisible = false, Closable = true, Draggable = true,
                ShouldRender = InWorld, TitleProvider = () => _loc.T("pz.sum.title"),
            },
            BuildSummonRoot(),
            OnClose: CloseSummonWindow));
        _sumCenterer = new WindowCenterer(_services.Framework, w, WindowCenterer.CentreOf(_panelWin));
        return w;
    }

    // ── 4 Hz while shown, and on every state change ──────────────────────────────────────────────────────────────
    private void SumUiTick()
    {
        var lang = _loc.T("pz.sum.title");   // a language switch swaps the catalog instance
        int count = _services.Summons.Summoned.Count;
        float cd = _services.Summons.SearchCooldown;
        int wait = cd > 0f ? (int)MathF.Ceiling(cd) : 0;
        // Transient notes run out (Summoned / already here / failed header lines go back to "N summoned").
        if ((_sumNote is SumNote.Done or SumNote.Already or SumNote.Full or SumNote.Unavailable)
            && _sumClock - _sumNoteAt >= SumNoteSec) { _sumNote = SumNote.None; _sumTextKey = null; }
        if (ReferenceEquals(_sumTextKey, lang) && count == _sumCountShown && wait == _sumWaitN) return;
        _sumTextKey = lang;
        _sumCountShown = count;
        _sumWaitN = wait;
        _sumWaitLabel = wait > 0 ? _loc.TFormat("pz.sum.wait", wait) : T("pz.sum.searchBtn");
        _sumDoneSub = T("pz.sum.doneSub");
        _sumFailSub = T("pz.sum.failSub");
        string q = _sumAsked;
        _sumMsg = _sumFind switch
        {
            SumFind.Searching => T("pz.sum.searching"),
            SumFind.Found => "",
            SumFind.NoneFound => _loc.TFormat("pz.sum.none", q),
            SumFind.Cooldown => T("pz.sum.tooSoon"),
            SumFind.Failed => T("pz.sum.failed"),
            _ => T("pz.sum.empty"),
        };
        string n = _sumNoteName;
        (_sumStatus, _sumTone) = _sumNote switch
        {
            SumNote.Loading => (_loc.TFormat("pz.sum.loading", n), 0),
            SumNote.Done => (_loc.TFormat("pz.sum.done", n), 1),
            SumNote.Already => (_loc.TFormat("pz.sum.already", n), 1),
            SumNote.Failed => (_loc.TFormat("pz.sum.failNote", n), 2),
            SumNote.Full => (T("pz.sum.full"), 2),
            SumNote.Unavailable => (T("pz.sum.unavailable"), 2),
            _ => (_loc.TFormat("pz.sum.count", count), 0),
        };
    }

    private ColorRgba SumStatusColor() => _sumTone switch { 1 => SuccessColor(), 2 => DangerColor(), _ => MutedColor() };

    // ── header glyph: the clone art's size for the live canvas scale (re-picked only when the scale changes) ─────────
    private static readonly int[] SumGlyphSizes = { 16, 18, 24, 32, 36, 48, 64 };
    private float _sumIconScale = -1f;
    private byte[]? _sumIconPng;

    private byte[]? SumIconPng()
    {
        float scale = CanvasToScreen();
        if (scale == _sumIconScale) return _sumIconPng;
        _sumIconScale = scale;
        int px = StyleMath.PickIconSize(SumGlyphSizes, HeaderGlyph * scale);
        return _sumIconPng = EmbeddedPng("Stellar.PhotoStudio.motion.clone-" + px + ".png");
    }

    // ToolHeader's shape (Style/Plugin.Style.Panels.cs) with IconTile's accent tile around the clone glyph.
    private HudElement SumHeader()
    {
        const float pad = (HeaderTileSize - HeaderGlyph) / 2f;
        var tile = new CellElement(new BubbleElement(new RowElement(new HudElement[]
            {
                new CellElement(new ImageElement(SumIconPng, HeaderGlyph, HeaderGlyph) { Live = true, Crisp = true }, Width: HeaderGlyph),
            }, Gap: 0.01f, Justify: RowJustify.Center))
        {
            FillColorFn = () => Fade(AccentColor()), CornerRadius = MathF.Round(HeaderTileSize * 0.22f), PaddingX = pad, PaddingY = pad,
        }, Width: HeaderTileSize);
        return new RowElement(new HudElement[]
        {
            tile,
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(Loc("pz.sum.title"), Color: () => TextColor(), Emphasis: true, NoWrap: true) { Ellipsize = true },
                StatusText(() => _sumStatus, SumStatusColor),
            }, Gap: 2f), Weight: 1f),
        }, Gap: 10f);
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildSummonRoot() => new ColumnElement(new HudElement[]
    {
        SumHeader(),
        SectionPanel("pz.sum.search", "pz.sum.searchHint", new HudElement[]
        {
            new RowElement(new HudElement[]
            {
                new CellElement(new InputElement(() => _sumQuery, s => { SetSumQuery(s); SumSearch(); }, SumInputW,
                    SetSumQuery) { SingleLine = true, AutoFocus = true }, Width: SumInputW),
                new CellElement(Pill(PillKind.Primary, () => SumCanSearch ? T("pz.sum.searchBtn") : _sumWaitLabel, SumSearch,
                    SumPillW - 2f * PillPadX, () => SumCanSearch), Width: SumPillW),
            }, Gap: RowGap),
        }),
        SectionPanel("pz.sum.matches", "pz.sum.matchesHint", new HudElement[] { SumMatchesBody() }),
    }, Gap: 8f);

    private HudElement SumMatchesBody()
    {
        var pool = new HudElement[SumPool];
        for (int i = 0; i < pool.Length; i++) pool[i] = SumRow(i);
        return new ConditionalElement(() => SumMatches.Count > 0,
            new VirtualListElement(Count: () => SumMatches.Count, RowHeight: SumRowPitch, Pool: pool,
                OnWindow: first => _sumOffset = first, Height: SumListH)
            { ResetScroll = () => { if (!_sumScrollReset) return false; _sumScrollReset = false; return true; } },
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f, SumListH),   // the list's height: the window never changes size
                new TextElement(() => _sumMsg, Color: () => MutedColor(), Width: SumInnerW - 20f, Align: TextAlign.Center,
                    NoWrap: true) { Ellipsize = true },
            }, Gap: 0.01f, Justify: RowJustify.Center));
    }

    private SummonMatch? SumRowAt(int i)
    {
        int k = _sumOffset + i;
        var list = SumMatches;
        return k >= 0 && k < list.Count ? list[k] : null;
    }

    private bool SumRowDone(int i, float within) =>
        SumRowAt(i) is { } m && m == _sumDoneFor && _sumClock - _sumDoneAt < within;

    private string SumRowSub(int i)
    {
        var m = SumRowAt(i);
        if (m == null) return "";
        if (m == _sumFailFor) return _sumFailSub;
        if (SumRowDone(i, SumNoteSec)) return _sumDoneSub;
        var fmt = _loc.T("pz.sum.sub");
        if (m != _sumSubFor[i] || !ReferenceEquals(_sumSubKey[i], fmt))
        {
            _sumSubFor[i] = m;
            _sumSubKey[i] = fmt;
            _sumSubText[i] = _loc.TFormat("pz.sum.sub", m.ShowId, m.ClassName, m.Level);
        }
        return _sumSubText[i];
    }

    private ColorRgba SumRowSubColor(int i)
    {
        if (SumRowAt(i) is { } m && m == _sumFailFor) return DangerColor();
        return SumRowDone(i, SumNoteSec) ? SuccessColor() : MutedColor();
    }

    private ColorRgba SumRowFill(int i) =>
        Fade(SumRowDone(i, SumFlashSec) ? StyleMath.Over(SuccessColor() with { A = 0.22f }, TileColor()) : TileColor());

    private string SumPillLabel(int i) =>
        _sumPending != null && _sumPendingFor != null && _sumPendingFor == SumRowAt(i) ? "…" : T("pz.sum.summon");

    private void SumRowClick(int i)
    {
        if (SumRowAt(i) is { } m) SumSummon(m);   // Plugin.Summon.cs
    }

    private HudElement SumRowPill(int i)
    {
        Func<bool> en = () => SumCanSummon && SumRowAt(i) != null;
        const float label = SumPillW - 2f * PillPadX;
        // Every row Primary (user decision 2026-12-02); disabled / "…" stays the recessed twin via en.
        return Pill(PillKind.Primary, () => SumPillLabel(i), () => SumRowClick(i), label, en, TileColor);
    }

    // Pool element = Column[44 px tile, 2 px spacer] (a VirtualList slot stretches its child, so the gap is part of it).
    private HudElement SumRow(int i) => new ColumnElement(new HudElement[]
    {
        new BubbleElement(new RowElement(new HudElement[]
        {
            SumAvatarCell(i),
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(() => SumRowAt(i)?.Name ?? "", Color: () => TextColor(), NoWrap: true, FontSize: 13)
                    { Bold = true, Ellipsize = true },
                new TextElement(() => SumRowSub(i), Color: () => SumRowSubColor(i), NoWrap: true, FontSize: 11) { Ellipsize = true },
            }, Gap: 1f), Weight: 1f),
            new CellElement(new RowElement(new HudElement[] { new SpacerElement(0f, SumRowH), SumRowPill(i) }, Gap: 0.01f),
                Width: SumPillW),
        }, Gap: RowGap))
        {
            FillColorFn = () => SumRowFill(i), CornerRadius = TileRadius, PaddingX = 8f, PaddingY = 0f,
        },
        new SpacerElement(0f, SumRowGap),
    }, Gap: 0.01f);

    // ── 36 px portrait: the framework's name-card portrait (custom photo / chosen / default), cheap per frame ────────
    private object? SumAvatarTex(int i)
    {
        int k = _sumOffset + i;
        var s = _sumSearch;
        if (s == null || s.State != SummonSearchState.Found || k < 0 || k >= s.Matches.Count) { _sumAvHas[i] = false; return null; }
        var tex = s.Portrait(k, out _sumAvUv[i]);
        _sumAvHas[i] = tex != null;
        return tex;
    }

    private UvRect SumAvatarUv(int i) => _sumAvHas[i] ? _sumAvUv[i] : new UvRect(0f, 0f, 1f, 1f);

    // Loading = a neutral tile breathing over ~1.6 s; loaded = no fill (the portrait covers the box).
    private ColorRgba SumAvatarFill(int i)
    {
        if (_sumAvHas[i]) return Transparent;
        float a = 0.10f + 0.08f * (0.5f + 0.5f * MathF.Sin(_sumClock * 4f));
        return StyleMath.Over(MutedColor() with { A = a }, TileColor());
    }

    private HudElement SumAvatarCell(int i) => new CellElement(new BubbleElement(
        new GameTextureElement(() => SumAvatarTex(i), (int)SumAvatar, (int)SumAvatar, () => SumAvatarUv(i)) { CornerRadius = 8 })
        {
            FillColorFn = () => SumAvatarFill(i), CornerRadius = 8f, PaddingX = 0f, PaddingY = 0f,
        }, Width: SumAvatar);
}
