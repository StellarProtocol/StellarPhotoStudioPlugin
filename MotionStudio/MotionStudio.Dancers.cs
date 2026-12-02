using System;
using System.Runtime.CompilerServices;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — DANCERS panel (prototype §1 / §4 / §5c / §6): caption "DANCERS" + accent "N / 20" + hint, then ONE card
// per dancer in a scrolling list, then ONE row of pills [+ Copy · + Player (Primary) · + Monster · Clear].
//
// Card = a Tile bubble: line 1 = label (62) · "Dance" ComboBox (fills) · move (You: the HIDE ME eye) · ✕ (You: blank; while
// the group loads: that dancer's progress "ready" / "NN%" / "waiting"); then the card's lower lines (.DancerLines.cs):
// layer lines ("Face / lip" / "Extra", ＋ and ✕), or the muted "+ Add a file (face, lip or hands)" line, the T-pose hint
// line, the red "Couldn't read this file" line.
//
// CARD HEIGHT RULE (phase 2b decision): a card is as tall as its lines — 28 px each, 2 px apart, 4 px padding — so the
// usual card (dance + one more line) is 66 px, and only a dancer with 2–3 layers, a T-pose hint next to a layer, or an
// unreadable file grows. The list is a VariableHeight VirtualList (fw ≥ 2.25) with RowId (the dancer's identity) +
// RowRevision (its line layout): a card that gains / loses a line is re-measured IN PLACE and the rows below re-flow
// while the topmost visible card holds still — the list never jumps, and its VIEWPORT is fixed (FixedHeight), so the
// window never changes height.
// "You" is the FIRST card of that list, not a separate pinned card above it: a pinned card that grows (You with a second
// layer) would have to push the list down or grow the window — neither is allowed (fixed height, no jumps), and the
// toolkit has no "sticky" row or top-aligned column. At the top of the list (where it starts) it looks exactly like the
// prototype; it scrolls away only when you scroll down through the copies.
//
// Pooled rows: pool slot r shows data row first + r (0 = You); every Func resolves the dancer through MpRowSlot(r), and
// per-slot hover flags reset when the slot shows another dancer (house rule "rows reset per-slot UI state on rebind").
// The list ALWAYS reserves a 9 px scrollbar strip on the right, so the cards are 9 px narrower than the panel.
internal sealed partial class MotionStudio
{
    private const float MsLineH = 28f, MsLineGap = 2f, MsCardPadY = 4f, MsCardPadX = 6f, MsCardGap = 2f;
    private const float MsCardMinH = 2f * MsLineH + MsLineGap + 2f * MsCardPadY;          // 66: dance + one more line
    private const float MsCardPitch = MsCardMinH + MsCardGap;                              // 68
    // Balances the two columns (MotionStudio.Window.cs): the right column ≈ 826 px (PLAY 218 · MUSIC 138 · CAMERA 274 ·
    // MORE 172 + 3 × 8), the left = SONG 138 + 8 + DANCERS (76 + this; one pill row). Tune here if the in-game measure
    // differs. 2026-12-02: 532 → 570 — PLAY gained its always-reserved "may look choppy" row (32 + the 6 px panel gap,
    // MotionStudio.RateWarn.cs), the window grew 38 px. 570 → 604 — the footer pills went back to ONE row: the freed
    // 28 px row + its 6 px panel gap went to the list, so the window keeps its accepted height.
    private const float MsDancerListH = 604f;
    private const int   MsDancerPool = 12;                                                 // 604 / 68 ≈ 8.9 visible + 3.1
    private const float MsCardW = MsLeftInner - MpScrollLane;                              // 441
    private const float MsLabelW = 62f, MsIconW = 28f, MsCardRowGap = 6f, MsProgW = 54f;
    // Line-1 Dance combo = card inner − label − pin / eye − the ✕ slot − 3 gaps. A combo's Width is also its MINIMUM and
    // its caption box (Width − 24, fw Dropdown.Pill.cs), so it takes the ✕ slot at its widest (the loading progress
    // text, 54) — 267; outside loading the cell still stretches the pill to 293, the caption stays 243 wide, centred.
    private const float MsDanceComboW = MsCardW - 2f * MsCardPadX - MsLabelW - MsIconW - MsProgW - 3f * MsCardRowGap;
    // Footer pills, ONE row (short labels, user-approved 2026-12-02): [+ Copy] [+ Player] (Primary) [+ Monster] [Clear].
    // Each cell fits its longest locale (house R10: bold 13 ≈ 7.5 px per Latin char / 13 per CJK, + slack); label box =
    // cell − 24 (MpPillInset): + Copy 80 ≥ "+ Salinan" ≈ 68 · + Player 86 ≥ "+プレイヤー" ≈ 73 · + Monster 96 ≥
    // "+モンスター" ≈ 86 · Clear 74 ≥ "Burahin" ≈ 53. 104 + 110 + 120 + 98 + 3 × 6 = 450 = the left column inside.
    // Plain ASCII "+" in every locale: the fullwidth "＋" isn't trusted in a bold pill label.
    private const float MsFootGap = 6f;
    private const float MsCopyPillW = 104f, MsPlayerPillW = 110f, MsMonsterPillW = 120f, MsClearPillW = 98f;
    private const int   MsHelpTposeId0 = 6;   // T-pose "?" help ids: 6 .. 6 + MsDancerPool − 1 (one per pool slot)

    private int _mpStageFirst;      // first data row the pool shows (VirtualList OnWindow); data row 0 = You
    private int _mpStageScrollSeq;  // bumped on every append → the list jumps to the bottom (ScrollToBottomRequest)
    private int _mpCountFor = -1;
    private string _mpCountText = "";

    private readonly bool[]      _mpXHover    = new bool[MsDancerPool];
    private readonly MpDancer?[] _mpXHoverFor = new MpDancer?[MsDancerPool];
    private readonly bool[]      _mpPinHover    = new bool[MsDancerPool];
    private readonly MpDancer?[] _mpPinHoverFor = new MpDancer?[MsDancerPool];
    private readonly MsCap[]     _msDanceCap = MsCaps(MsDancerPool);

    private static MsCap[] MsCaps(int n) { var a = new MsCap[n]; for (int i = 0; i < n; i++) a[i] = new MsCap(); return a; }

    // Pool slot → the dancer slot it shows right now (0 = You).
    private int MpRowSlot(int r) => _mpStageFirst + r;
    private bool MsIsYouRow(int r) => MpRowSlot(r) == 0;

    // A copy was appended at the bottom (Add copy here, Clone player, Add monster, probe ghost): scroll it into view.
    private void MpStageAppended() => _mpStageScrollSeq++;

    private string MpStageCountText()
    {
        if (_mpCopyCount != _mpCountFor)
        {
            _mpCountFor = _mpCopyCount;
            _mpCountText = Inv(_mpCopyCount) + " / " + Inv(MpMaxCopies);
        }
        return _mpCountText;
    }

    // A house pill filling a fixed `cell`-wide slot exactly (a house pill's natural width = label box + 24).
    private static HudElement MpPillCell(HudElement pill, float cell) => new CellElement(pill, Width: cell);

    // RowId / RowRevision for the variable-height list: identity = the dancer object, revision = its line layout.
    private long MsCardId(int i) => MpDancerAt(i) is { } d ? RuntimeHelpers.GetHashCode(d) : -1 - i;
    private long MsCardRev(int i) => MpDancerAt(i) is { } d ? MsCardLayout(d) : 0;   // MotionStudio.DancerLines.cs

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MsDancersPanel()
    {
        var pool = new HudElement[MsDancerPool];
        for (int k = 0; k < pool.Length; k++)   // pool element = Column[card, 2 px spacer] (house R15: the slot stretches)
            pool[k] = new ColumnElement(new HudElement[] { MsCard(k), new SpacerElement(0f, MsCardGap) }, Gap: 0.01f);
        return SectionPanel(null, null,
            new RowElement(new HudElement[]
            {
                new TextElement(() => MsUpper(L("ms.dancers.cap")), Color: () => MutedColor(), NoWrap: true, FontSize: 12)
                    { Bold = true },
                new TextElement(MpStageCountText, Color: () => EnsureContrast(Menu.MenuAccent, PanelColor(), 3f), NoWrap: true,
                    FontSize: 12) { Bold = true },
                new SpacerElement(0f),   // flexible: pushes the hint to the right edge
                new TextElement(() => L(_mpHideMe ? "ms.dancers.hintEye" : "ms.dancers.hint"), Color: () => MutedColor(),
                    NoWrap: true) { Ellipsize = true },
            }, Gap: 6f),
            new VirtualListElement(Count: () => 1 + _mpCopyCount, RowHeight: MsCardPitch, Pool: pool,
                OnWindow: first => _mpStageFirst = first, Height: MsDancerListH)
            {
                VariableHeight = true, FixedHeight = true, ScrollToBottomRequest = () => _mpStageScrollSeq,
                RowId = MsCardId, RowRevision = MsCardRev,
            },
            MsLinkBalance(),   // Developer Mode: +28 px (+ its 6 px gap) = the PLAY panel's LINK row (MotionStudio.LinkUi.cs)
            new RowElement(new HudElement[]
            {
                MsPill(() => MpCanAddCopy, false, "ms.dancers.plusCopy", MpAddCopy, MsCopyPillW),
                MsPill(() => MpStageUsed < MpMaxCopies, true, "ms.dancers.plusPlayer", OpenClonePlayer, MsPlayerPillW),
                MsPill(() => MpStageUsed < MpMaxCopies, false, "ms.dancers.plusMonster", OpenAddMonster, MsMonsterPillW),
                MsPill(() => MpCanRemoveCopies, false, "ms.dancers.clear", MpRemoveAllCopies, MsClearPillW),
            }, Gap: MsFootGap));
    }

    // A Primary / Neutral house pill in a fixed cell, recessed while `enabled` is false.
    private HudElement MsPill(Func<bool> enabled, bool primary, string key, Action click, float cell)
    {
        float w = cell - MpPillInset;
        Func<string> label = () => L(key);
        return MpPillCell(PillOrRecessed(enabled, primary ? PrimaryButton(label, click, w) : NeutralButton(label, click, w),
            label, PanelColor, w), cell);
    }

    // One card for pool slot r: line 1 + the lower lines (.DancerLines.cs). Fill = Tile; green ~1 s after a move here /
    // a "Fix arms" (MotionStudio.Move.cs, .DancerLines.cs).
    private HudElement MsCard(int r) => new CellElement(new BubbleElement(new ColumnElement(new HudElement[]
        {
            MsCardLine1(r),
            MsLayerLine(r, 0), MsLayerLine(r, 1), MsLayerLine(r, 2),
            MsAddFileLine(r), MsTposeLine(r), MsBadFileLine(r),
        }, Gap: MsLineGap))
        {
            FillColorFn = () => MsCardFill(MpRowSlot(r)), CornerRadius = 6f, PaddingX = MsCardPadX, PaddingY = MsCardPadY,
            // Place mode: the copy's card gets the accent outline (prototype .sel, 2 px inside the edge)
            OutlineColorFn = () => MpPlacing(MpDancerAt(MpRowSlot(r))) ? Menu.MenuAccent : null, OutlineWidth = 2f,
        }, Width: MsCardW);

    private HudElement MsCardLine1(int r) => new RowElement(new HudElement[]
    {
        new CellElement(new ConditionalElement(() => MsIsYouRow(r),
            new TextElement(() => MpSlotName(0), Color: () => MpYouLabelColor(), NoWrap: true) { Bold = true, Ellipsize = true },
            new TextElement(() => MpRowName(MpRowSlot(r)), Color: () => TextColor(), NoWrap: true, Width: MsLabelW)
                { Ellipsize = true }), Width: MsLabelW),
        new CellElement(MsPicker(() => MsDanceCombo().Rows, () => MsDanceCaption(r),
            () => MsComboIndexOf(MsDanceCombo(), MpDancerAt(MpRowSlot(r))?.Motion),
            i => { if (MsComboPick(_msDanceRows, i, out var f)) MsSetDance(MpRowSlot(r), f); }, MsDanceComboW), Weight: 1f),
        new ConditionalElement(() => MsIsYouRow(r), MpEyeIcon(), MpMoveIcon(r)),   // You: HIDE ME eye (.HideMe.cs)
        new ConditionalElement(() => _mpState == MpState.Loading,
            new CellElement(new TextElement(() => MpRowProg(MpRowSlot(r)), Color: () => MpRowProgColor(MpRowSlot(r)),
                Width: MsProgW, Align: TextAlign.Right, NoWrap: true) { Ellipsize = true }, Width: MsProgW),
            new ConditionalElement(() => MsIsYouRow(r), new SpacerElement(MsIconW, MsLineH), MpRemoveIcon(r))),
    }, Gap: MsCardRowGap);

    private string MsDanceCaption(int r)
    {
        var d = MpDancerAt(MpRowSlot(r));
        return MsCaption(_msDanceCap[r], "ms.card.dance", d?.Motion?.Name ?? L("ms.standStill"));
    }

    // The framework's default pill fill is Neutral composed on the PANEL — on a Tile it came out 3 RGB levels from the
    // tile, so only the anti-aliased caps showed ("ghost blobs"). On a tile the icon buttons compose Neutral on the TILE.
    private ColorRgba MpTileDdFill() => Over(Menu.MenuMuted with { A = NeutralMix }, TileColor());

    // ── ✕ (remove this copy) ──────────────────────────────────────────────────────────────────────────────────────
    // Icon-only ✕: a round 28×28 bubble (r13) — muted glyph at rest; red glyph on a soft red wash on hover.
    private bool MpXHovered(int r)
    {
        var d = MpDancerAt(MpRowSlot(r));
        if (d != _mpXHoverFor[r]) { _mpXHoverFor[r] = d; _mpXHover[r] = false; }
        return _mpXHover[r];
    }

    private HudElement MpRemoveIcon(int r) => MsXButton(() => MpXHovered(r),
        over => { _mpXHover[r] = over; _mpXHoverFor[r] = MpDancerAt(MpRowSlot(r)); }, () => MpRemoveCopyAt(MpRowSlot(r)));

    private HudElement MsXButton(Func<bool> hovered, Action<bool> onHover, Action click) => new BubbleElement(
        new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MsIconW),   // height strut: the bubble is exactly 28 high
            new TextElement(() => "✕", NoWrap: true, Width: MsIconW, Align: TextAlign.Center,
                Color: () => hovered() ? EnsureContrast(RemoveGlyph, Over(RemoveWash, TileColor()), 3f) : MutedColor()),
        }, Gap: 0.01f, Justify: RowJustify.Center), OnClick: click)
        { Bare = true, OnHover = onHover })   // Bare: no square default wash — the hover is the round bubble fill
    {
        FillColorFn = () => hovered() ? RemoveWash : Transparent,
        CornerRadius = RoundRadius(MsIconW), PaddingX = 0f, PaddingY = 0f,
    };

    // ── move = Place mode for this copy (MotionStudio.Place.cs) ───────────────────────────────────────────────────
    // House round icon button: Bubble r13 → Selectable{Bare}, Neutral composed on the TILE, hover lighter; the white flat
    // four-arrow glyph (pre-drawn 16 / 20 / 24 / 32 px, tools/icons/gen-move-icon.py). LIT (copy stands away from its
    // anchor, or is the one in Place mode) = the accent wash bubble. For ~1 s after "To me" the green check shows instead.
    // The click needs the button's rect (the popover opens beside the card) → OnClickWithRect.
    private bool MpPinHovered(int r)
    {
        var d = MpDancerAt(MpRowSlot(r));
        if (d != _mpPinHoverFor[r]) { _mpPinHoverFor[r] = d; _mpPinHover[r] = false; }
        return _mpPinHover[r];
    }

    private ColorRgba MpMoveFill(int r)
    {
        var d = MpDancerAt(MpRowSlot(r));
        var b = MpPlacing(d) || MpPlaceLit(d) ? Over(Menu.MenuAccent with { A = 0.35f }, TileColor()) : MpTileDdFill();
        return MpPinHovered(r) ? Over(TextColor() with { A = 0.08f }, b) : b;
    }

    private HudElement MpMoveIcon(int r) => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MsIconW),   // height strut
            new CellElement(new ConditionalElement(() => MpMoveFlashing(MpRowSlot(r)),
                new RowElement(new HudElement[] { MsCheck(() => true) }, Gap: 0.01f, Justify: RowJustify.Center),
                new RowElement(new HudElement[] { new ImageElement(MpMovePng, MpPinGlyph, MpPinGlyph) { Live = true } },
                    Gap: 0.01f, Justify: RowJustify.Center)), Width: MsIconW),
        }, Gap: 0.01f, Justify: RowJustify.Center),
        OnClick: () => { })   // the work is in OnClickWithRect
    {
        Bare = true,
        OnHover = over => { _mpPinHover[r] = over; _mpPinHoverFor[r] = MpDancerAt(MpRowSlot(r)); },
        OnClickWithRect = at => MpPlaceToggle(MpRowSlot(r), at),
    })
    {
        FillColorFn = () => MpMoveFill(r),
        CornerRadius = RoundRadius(MsIconW), PaddingX = 0f, PaddingY = 0f,
    };

    // Card glyph size in canvas units (the move glyph + the HIDE ME eye, .HideMe.cs).
    private const int MpPinGlyph = 16;
}
