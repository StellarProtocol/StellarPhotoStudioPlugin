using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — STAGE panel (approved redesign 2026-11-18; addendum 20 COPIES): caption "STAGE" + accent "N / 20" + hint,
// then "You" (accent bold, no ✕) pinned on top and the copies (Copy 1..20) in a pooled scrolling list below it: 6 rows
// visible, the same total height as the old 7 fixed rows (28 + 2 + 6×30 − 2 = 208), so the window never grows. A new
// copy is appended at the bottom and the list jumps to it. Each row is a tile: label · pill dropdown of every .vmd (name +
// muted length) plus "Stand still" · pin · right slot. The pin (addendum MOVE HERE option A) is a 28×28 round icon button
// that moves that copy to where you stand (MotionStudio.Move.cs); "You" has the HIDE ME eye there (.HideMe.cs) + a blank ✕ slot so the
// dropdowns line up. The right slot is the icon-only ✕ (copies only) — or, while the group loads, that row's progress
// ("ready" green / "NN%" / "waiting"); the pin stays and works while loading.
// Pills (addendum CLONE PLAYER): [Add copy here · Add player… (Primary, opens the Clone player window —
// MotionStudio.CloneWindow.cs) · Remove copies], both add pills recessed at 20 copies (Add copy here also while
// loading / after a clone clash), then a second row: [Add monster…] (addendum ADD MONSTER, Neutral, opens
// .MonsterWindow.cs) · flexible gap · [Motion fixes… · Open folder]. A cloned player's / monster's row is labelled with
// its name, cut to the 62 px label cell with "…".
//
// Pooled rows (house rule "rows reset per-slot UI state on rebind"): row key r = 0 is You, r = 1..MpStagePool are the
// VirtualList pool; MpRowSlot(r) maps a key to the dancer slot it shows NOW (1 + first visible + r − 1), and every row
// Func resolves through it, so label, dropdown pick, progress, flash (by dancer identity, .Move.cs) and clicks follow a
// scroll. The ✕ / pin hover flags are keyed per row KEY and dropped when that key shows another dancer.
//
// Scroll lane: the VirtualList viewport is inset 9 px on the right for its scrollbar (5 px bar + 4 px gap,
// WindowBuilder.BuildScrollViewport), always, even when the rows fit. The copy tiles are therefore 9 px narrower than the
// panel, and the You tile is cut to the same width so the dropdown / pin / ✕ columns line up. Only the dropdown gives up
// the 9 px. Jump-to-new uses ScrollToBottomRequest, which the framework honours in VariableHeight mode only — every row
// still measures 30, so the variable list behaves like the uniform one.
//
// The pill dropdown is fixed 28 px tall (framework PillDdHeight), so a row is a 28 px tile (not 26) + 2 px gap. Every row
// Func reads cached state only (MotionIdx, the shared option list, cached progress strings).
//
// Widths are FIXED and add up to the row's inner width (house rule: weighted cells don't split equally, and a Cell
// narrower than its pill's natural width lets the pill overflow onto its neighbour — the "fused" pills of the first
// build). A house pill's natural width = label box + 2×PillPadX struts + 2×SelectablePadX (the non-Bare Selectable's
// own inset, re-created on the recessed twin) = label + 24, so a pill meant to fill a W-wide cell gets a W − 24 label.
internal sealed partial class MotionStudio
{
    private const float MpStageRowH = 28f, MpStageGap = 2f, MpStagePitch = MpStageRowH + MpStageGap;
    private const int   MpStageRows = 6, MpStagePool = MpStageRows + 3;               // 6 visible + scroll buffer
    private const float MpStageListH = MpStageRows * MpStagePitch - MpStageGap;        // 178: ends flush on a tile
    // Panel inner width: 476 window − 2×12 GlassMenu body inset − 2×10 SectionPanel padding (440 window measured 396
    // in-game; the MOVE HERE addendum widened the window by 36 for the pin, so every panel's cells grow by 36 too).
    private const float MpInnerW = 432f, MpRowGap = 8f, MpPillInset = 2f * (PillPadX + SelectablePadX);
    private const float MpScrollLane = 9f, MpStageRowW = MpInnerW - MpScrollLane;     // 423: every stage tile
    private const float MpStageTilePadX = 8f, MpStageLabelW = 62f, MpStageXW = 28f, MpStageProgW = 54f, MpStagePinW = 28f;
    // Tile inner (407) = label · dropdown · pin · ✕ slot; while loading the ✕ slot widens to the progress text and the
    // dropdown gives up the difference (prototype: the dropdown is flex:1). The pin keeps its place in both.
    private const float MpStageDropW = MpStageRowW - 2f * MpStageTilePadX - MpStageLabelW - MpStagePinW - MpStageXW
                                       - 3f * MpRowGap;                                                             // 265
    private const float MpStageDropLoadW = MpStageDropW + MpStageXW - MpStageProgW;                                 // 239
    private const float MpStageRightW = MpStageDropW + 2f * MpRowGap + MpStagePinW + MpStageXW;                     // 337
    private const float MpStagePillCell = (MpInnerW - 2f * MpRowGap) / 3f;   // three equal pills (≈138.7)
    private const float MpOpenFolderW = 104f, MpStagePillRowGap = 4f;          // Open folder: 80 px label + 24
    private const float MpFixesPillW = 120f;   // "Motion fixes…": ~92 px bold-13 label + 24 (MotionStudio.FixesWindow.cs)
    // "Add monster…" (addendum ADD MONSTER, left end of the second row; MotionStudio.MonsterWindow.cs): ~94 px label + 24.
    // 122 + flex + 120 + 8 + 104 fits the 432 px row, so the window doesn't grow.
    private const float MpMonsterPillW = 122f;

    // Per row KEY (0 = You, 1..MpStagePool = pool rows), not per dancer slot: a pool row rebinds to another dancer on scroll.
    private readonly bool[]      _mpXHover    = new bool[1 + MpStagePool];
    private readonly MpDancer?[] _mpXHoverFor = new MpDancer?[1 + MpStagePool];
    private readonly bool[]      _mpPinHover    = new bool[1 + MpStagePool];
    private readonly MpDancer?[] _mpPinHoverFor = new MpDancer?[1 + MpStagePool];

    private int _mpStageFirst;      // first copy index (0-based) the pool shows (VirtualList OnWindow)
    private int _mpStageScrollSeq;  // bumped on every append → the list jumps to the bottom (ScrollToBottomRequest)
    private int _mpCountFor = -1;
    private string _mpCountText = "";

    // Row key → the dancer slot it shows right now.
    private int MpRowSlot(int r) => r == 0 ? 0 : _mpStageFirst + r;

    // A copy was appended at the bottom (Add copy here, Clone player, probe ghost): scroll it into view.
    private void MpStageAppended() => _mpStageScrollSeq++;

    // "N / 20" — rebuilt only when the count changes.
    private string MpStageCountText()
    {
        if (_mpCopyCount != _mpCountFor)
        {
            _mpCountFor = _mpCopyCount;
            _mpCountText = _mpCopyCount.ToString(CultureInfo.InvariantCulture) + " / " + MpMaxCopies.ToString(CultureInfo.InvariantCulture);
        }
        return _mpCountText;
    }

    // A house pill filling a fixed `cell`-wide slot exactly (see the width note above).
    private static HudElement MpPillCell(HudElement pill, float cell) => new CellElement(pill, Width: cell);

    private HudElement MpStagePanel()
    {
        var pool = new HudElement[MpStagePool];
        for (int k = 0; k < pool.Length; k++)   // pool element = Column[28 px tile, 2 px spacer] (house R15: the slot stretches)
            pool[k] = new ColumnElement(new HudElement[] { MpStageRow(1 + k), new SpacerElement(0f, MpStageGap) }, Gap: 0.01f);
        const float w = MpStagePillCell - MpPillInset;
        // Caption row built here (SectionPanel draws none with caption = hint = null): it has to carry the accent count.
        return SectionPanel(null, null,
            new RowElement(new HudElement[]
            {
                new TextElement(() => "STAGE", Color: () => MutedColor(), NoWrap: true, FontSize: 12) { Bold = true },
                new TextElement(MpStageCountText, Color: () => EnsureContrast(Menu.MenuAccent, PanelColor(), 3f), NoWrap: true,
                    FontSize: 12) { Bold = true },
                new SpacerElement(0f),   // flexible: pushes the hint to the right edge
                new TextElement(() => _mpHideMe ? "eye = hide yourself (only on your screen)" : "pin = move copy to where you stand", Color: () => MutedColor(), NoWrap: true),
            }, Gap: 6f),
            new ColumnElement(new HudElement[]
            {
                new RowElement(new HudElement[] { new CellElement(MpStageRow(0), Width: MpStageRowW) }, Gap: 0.01f),
                new VirtualListElement(Count: () => _mpCopyCount, RowHeight: MpStagePitch, Pool: pool,
                    OnWindow: first => _mpStageFirst = first, Height: MpStageListH)
                { VariableHeight = true, ScrollToBottomRequest = () => _mpStageScrollSeq },
            }, Gap: MpStageGap),
            new ColumnElement(new HudElement[]
            {
                new RowElement(new HudElement[]
                {
                    MpPillCell(PillOrRecessed(() => MpCanAddCopy, NeutralButton(() => "Add copy here", MpAddCopy, w),
                        () => "Add copy here", PanelColor, w), MpStagePillCell),
                    MpPillCell(PillOrRecessed(() => MpStageUsed < MpMaxCopies, PrimaryButton(() => "Add player…", OpenClonePlayer, w),
                        () => "Add player…", PanelColor, w), MpStagePillCell),
                    MpPillCell(PillOrRecessed(() => MpCanRemoveCopies, NeutralButton(() => "Remove copies", MpRemoveAllCopies, w),
                        () => "Remove copies", PanelColor, w), MpStagePillCell),
                }, Gap: MpRowGap),
                new RowElement(new HudElement[]
                {
                    MpPillCell(NeutralButton(() => "Add monster…", OpenAddMonster, MpMonsterPillW - MpPillInset), MpMonsterPillW),
                    new SpacerElement(0f),   // flexible: Motion fixes… + Open folder sit at the right edge
                    MpPillCell(NeutralButton(() => "Motion fixes…", OpenMotionFixes, MpFixesPillW - MpPillInset), MpFixesPillW),
                    MpPillCell(NeutralButton(() => "Open folder", () => MpOpenFolder(), MpOpenFolderW - MpPillInset), MpOpenFolderW),
                }, Gap: MpRowGap),
            }, Gap: MpStagePillRowGap));
    }

    // One tile for row key r. No Conditional: You always exists, and the list shows only rows < Count.
    // No leading height strut: the 28 px dropdown / ✕ already set the height, and a strut would cost a row gap.
    private HudElement MpStageRow(int r) => new BubbleElement(new RowElement(new HudElement[]
        {
            new CellElement(MpStageLabel(r), Width: MpStageLabelW),
            new CellElement(new ConditionalElement(() => _mpState == MpState.Loading,
                new RowElement(new HudElement[]
                {
                    MpStageDropdown(r, MpStageDropLoadW),
                    MpPinSlot(r),
                    new TextElement(() => MpRowProg(MpRowSlot(r)), Color: () => MpRowProgColor(MpRowSlot(r)), Width: MpStageProgW,
                        Align: TextAlign.Right, NoWrap: true),
                }, Gap: MpRowGap),
                new RowElement(new HudElement[]
                {
                    MpStageDropdown(r, MpStageDropW),
                    MpPinSlot(r),
                    r == 0 ? new SpacerElement(MpStageXW, MpStageRowH) : MpRemoveIcon(r),   // You: empty ✕ slot
                }, Gap: MpRowGap)), Width: MpStageRightW),
        }, Gap: MpRowGap))
        {
            FillColorFn = () => MpStageRowFill(MpRowSlot(r)),   // green ~1 s after a move (MotionStudio.Move.cs)
            CornerRadius = 6f, PaddingX = MpStageTilePadX, PaddingY = 0f,
        };

    // You: a blank of the pin's size (dropdowns line up); copies: the pin button.
    private HudElement MpPinSlot(int r) => r == 0 ? MpEyeIcon() : MpPinIcon(r);   // You: the HIDE ME eye (.HideMe.cs)

    // The framework's default pill fill is Neutral composed on the PANEL — on a Tile it came out 3 RGB levels from the
    // tile (measured 56,53,61 vs 53,50,56), so only the anti-aliased caps showed: the "ghost blobs" either side of a
    // seemingly half-width pill. On a tile the pill is Neutral composed on the TILE, hover lifts it like a house pill.
    private ColorRgba MpTileDdFill() => Over(Menu.MenuMuted with { A = NeutralMix }, TileColor());

    private HudElement MpStageDropdown(int r, float width) =>
        new DropdownElement(() => MpDancerAt(MpRowSlot(r))?.MotionIdx ?? 0, () => _mpMotionOptions,
            i => MpPickMotion(MpRowSlot(r), i), Width: width)
        {
            Style = DropdownStyle.Pill, CornerRadius = RoundRadius(MpStageRowH), MaxVisibleRows = 8,
            FillColorFn = MpTileDdFill, HoverFillColorFn = () => Over(TextColor() with { A = 0.08f }, MpTileDdFill()),
        };

    // "You" = accent bold; "Copy N" / a cloned player's name = regular text (bold can't toggle live — fixed per row at
    // build), cut with "…" to the label cell.
    private HudElement MpStageLabel(int r) => r == 0
        ? new TextElement(() => MpSlotNames[0], Color: () => MpYouLabelColor(), NoWrap: true) { Bold = true }
        : new TextElement(() => MpRowName(MpRowSlot(r)), Color: () => TextColor(), NoWrap: true, Width: MpStageLabelW) { Ellipsize = true };

    // Icon-only ✕ (house icon button): a round 28×28 bubble (r13) — muted glyph at rest; red glyph on a soft red wash on
    // hover. Exactly fills the 28 px slot. The hover flag is keyed per row key and reset when the row shows another dancer
    // (a scroll, or removing Copy 2 shifts Copy 3 into its row).
    private bool MpXHovered(int r)
    {
        var d = MpDancerAt(MpRowSlot(r));
        if (d != _mpXHoverFor[r]) { _mpXHoverFor[r] = d; _mpXHover[r] = false; }
        return _mpXHover[r];
    }

    private HudElement MpRemoveIcon(int r) => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MpStageXW),   // height strut: the bubble is exactly 28 high
            new TextElement(() => "✕", NoWrap: true, Width: MpStageXW, Align: TextAlign.Center,
                Color: () => MpXHovered(r) ? EnsureContrast(RemoveGlyph, Over(RemoveWash, TileColor()), 3f) : MutedColor()),
        }, Gap: 0.01f, Justify: RowJustify.Center),
        OnClick: () => MpRemoveCopyAt(MpRowSlot(r)))
    {
        Bare = true,   // no square default wash: the hover is the round bubble fill
        OnHover = over => { _mpXHover[r] = over; _mpXHoverFor[r] = MpDancerAt(MpRowSlot(r)); },
    })
    {
        FillColorFn = () => MpXHovered(r) ? RemoveWash : Transparent,
        CornerRadius = RoundRadius(MpStageXW), PaddingX = 0f, PaddingY = 0f,
    };

    // ── pin = move this copy to where you stand ───────────────────────────────────────────────────────────────────
    // House round icon button: Bubble r13 (R1) → Selectable{Bare} (R2: the hover is the round fill, no square wash), Neutral
    // fill composed on the TILE (same as the dropdowns, MpTileDdFill), hover lighter (Text@0.08 over it). Content = one
    // Row holding the 28 px height strut and a fixed 28-wide cell (R4: the bubble is exactly 28×28): the white flat pin
    // glyph (16 canvas units, pre-drawn 16/24 px PNGs) — or, for ~1 s after a move, a green "✓" in the same cell.
    private bool MpPinHovered(int r)
    {
        var d = MpDancerAt(MpRowSlot(r));
        if (d != _mpPinHoverFor[r]) { _mpPinHoverFor[r] = d; _mpPinHover[r] = false; }
        return _mpPinHover[r];
    }

    private ColorRgba MpPinFill(int r) =>
        MpPinHovered(r) ? Over(TextColor() with { A = 0.08f }, MpTileDdFill()) : MpTileDdFill();

    private HudElement MpPinIcon(int r) => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MpStagePinW),   // height strut
            new CellElement(new ConditionalElement(() => MpMoveFlashing(MpRowSlot(r)),
                new TextElement(() => "✓", NoWrap: true, Width: MpStagePinW, Align: TextAlign.Center, Color: () => StatusOn),
                new RowElement(new HudElement[] { new ImageElement(MpPinPng, MpPinGlyph, MpPinGlyph) { Live = true } },
                    Gap: 0.01f, Justify: RowJustify.Center)), Width: MpStagePinW),
        }, Gap: 0.01f, Justify: RowJustify.Center),
        OnClick: () => MpMoveCopyHere(MpRowSlot(r)))
    {
        Bare = true,
        OnHover = over => { _mpPinHover[r] = over; _mpPinHoverFor[r] = MpDancerAt(MpRowSlot(r)); },
    })
    {
        FillColorFn = () => MpPinFill(r),
        CornerRadius = RoundRadius(MpStagePinW), PaddingX = 0f, PaddingY = 0f,
    };

    // Pin glyph: 16 canvas units × the live canvas→screen scale picks the pre-drawn 16 px or 24 px bitmap (house rule:
    // pre-drawn per size, never one master scaled). Cached until the scale changes so the Live image gets the SAME array
    // back (ImageElement.Live compares by reference).
    private const int MpPinGlyph = 16;
    private float _mpPinScale = -1f;
    private byte[]? _mpPinPicked;

    private byte[]? MpPinPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpPinScale && _mpPinPicked != null) return _mpPinPicked;
        _mpPinScale = scale;
        return _mpPinPicked = CachedPng(MpPinGlyph * scale <= 16.05f ? "pin-16.png" : "pin-24.png") ?? _mpPinPicked;
    }
}
