using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Add monster" MONSTERS panel (MotionStudio.MonsterWindow.cs): a VirtualList of 40 px tiles + 2 px gap, 5 rows of
// height (208), scrolling past 5 — the Clone player MATCHES list (.CloneRows.cs) without the avatar. Row = bold name (most
// common MonsterTable Name of the body) over a muted "Body <ModelID> · N names ·" + the tag (weighted cell) and a 72 px
// "Add" pill (first row Primary, the rest Neutral on the tile).
// Tag (house tag chip like Death Recap's, 16 px, bold 11 on an ~15 % wash): Dances (green) / Beast · stands up | four legs
// (amber, follows the SEARCH Beasts switch — addendum BEAST POSE SWITCH) /
// Moves partly (amber, addendum MOVES PARTLY: some bones match, no full body) /
// Can't dance (muted, faint wash); untried = plain muted "not tried yet" (no chip — bold can't toggle live, so the two are
// swapped by a Conditional).
// The pill turns recessed "…" on the row being added and recessed "Add" everywhere while an add runs, the stage is full or
// the group loads, and on Can't dance rows always. Feedback by ModelID (a refilter or a scroll never moves it): added →
// tile green ~1 s and the sub-line "Added as Copy N" ~3 s; can't dance → red "Can't dance · it has no arms or legs";
// load failed → red "Couldn't load this monster · try again" (both until the next add / search / chip change).
// With no rows the panel shows one centred muted line in a box of the list's height, so the window never changes size.
// Pooled rows read cached strings only: the localized "Body <id> · N names ·" (ms.mon.sub / ms.mon.subN) is cached per
// pool slot by (body, language); tag texts are single catalog lookups.
internal sealed partial class MotionStudio
{
    private const float MpmRowH = 40f, MpmRowGap = 2f, MpmRowPitch = MpmRowH + MpmRowGap;
    private const int   MpmRows = 5, MpmPool = MpmRows + 3;
    private const float MpmListH = MpmRows * MpmRowPitch - MpmRowGap;   // 208: ends flush with a tile
    private const float MpmTilePadX = 8f, MpmTagH = 16f;

    private int _mpmOffset;
    private bool _mpmScrollReset;
    private readonly MpmBody?[] _mpmSubFor = new MpmBody?[MpmPool];
    private readonly int[] _mpmSubGen = new int[MpmPool];
    private readonly string[] _mpmSubText = new string[MpmPool];

    private HudElement MpmListBody()
    {
        var pool = new HudElement[MpmPool];
        for (int i = 0; i < pool.Length; i++) pool[i] = MpmRow(i);
        return new ConditionalElement(() => _mpmView.Count > 0,
            new VirtualListElement(Count: () => _mpmView.Count, RowHeight: MpmRowPitch, Pool: pool,
                OnWindow: first => _mpmOffset = first, Height: MpmListH)
            { ResetScroll = () => { if (!_mpmScrollReset) return false; _mpmScrollReset = false; return true; } },
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MpmListH),   // the list's height
                new TextElement(MpmEmptyMsg, Color: () => MutedColor(), Width: MpmInnerW - 20f, Align: TextAlign.Center,
                    NoWrap: true) { Ellipsize = true },
            }, Gap: 0.01f, Justify: RowJustify.Center));
    }

    private string MpmEmptyMsg()
    {
        if (_mpmAll == null) return _mpmBuildFailed ? MpmUnavailNote : MpmLoadingNote;
        if (_mpmDancesOnly && _mpmQuery.Trim().Length == 0) return L("ms.mon.noneDances");
        return L("ms.mon.noMatch");
    }

    private MpmBody? MpmRowAt(int i)
    {
        int k = _mpmOffset + i;
        return k >= 0 && k < _mpmView.Count ? _mpmView[k] : null;
    }

    private bool MpmRowDone(int i, float within) =>
        MpmRowAt(i) is { } b && b.ModelId == _mpmDoneFor && MpNow - _mpmDoneAt < within;

    // 0 = Body line + tag · 1 = "Added as Copy N" (green) · 2 = can't dance (red) · 3 = load failed (red)
    private int MpmRowNote(int i)
    {
        if (MpmRowAt(i) is not { } b) return 0;
        if (b.ModelId == _mpmCantFor) return 2;
        if (b.ModelId == _mpmFailFor) return 3;
        return MpmRowDone(i, MpmAddedNoteSec) ? 1 : 0;
    }

    private string MpmRowNoteText(int i) => MpmRowNote(i) switch { 1 => _mpmDoneSub, 2 => MpmCantSubText, 3 => MpmFailSub, _ => "" };

    private ColorRgba MpmRowNoteColor(int i) => MpmRowNote(i) == 1 ? StatusOn : ErrorText;

    private ColorRgba MpmRowFill(int i) =>
        MpmRowDone(i, MpmAddedFlashSec) ? Over(StatusOn with { A = 0.22f }, TileColor()) : TileColor();

    private MpmTag MpmRowTag(int i) => MpmRowAt(i) is { } b ? MpmTagOf(b.ModelId) : MpmTag.Unknown;

    private string MpmTagText(int i) => MpmRowTag(i) switch
    {
        MpmTag.Dances => L("ms.mon.tag.dances"),
        MpmTag.Beast => L(_mpBeastFour ? "ms.mon.tag.beastFour" : "ms.mon.tag.beastStand"),
        MpmTag.Partly => L("ms.mon.tag.partly"), MpmTag.Cant => L("ms.mon.tag.cant"), _ => "",
    };

    private ColorRgba MpmTagHue(int i) => MpmRowTag(i) switch
    {
        MpmTag.Dances => StatusOn, MpmTag.Beast or MpmTag.Partly => MpWarnAmber, _ => MutedColor(),
    };

    private ColorRgba MpmTagFill(int i) => MpmRowTag(i) == MpmTag.Cant
        ? Over(White with { A = 0.06f }, TileColor())
        : Over(MpmTagHue(i) with { A = 0.15f }, TileColor());

    private ColorRgba MpmTagTextColor(int i) => MpmRowTag(i) == MpmTag.Cant ? MutedColor() : EnsureContrast(MpmTagHue(i), MpmTagFill(i), 3f);

    // The tag chip: 16 px high, round (R1: 16/2 − 1 = 7), bold 11, hugging its text.
    private HudElement MpmTagChip(int i) => new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MpmTagH),
            new TextElement(() => MpmTagText(i), Color: () => MpmTagTextColor(i), NoWrap: true, FontSize: 11) { Bold = true },
        }, Gap: 0.01f, Justify: RowJustify.Center))
    {
        FillColorFn = () => MpmTagFill(i), CornerRadius = RoundRadius(MpmTagH), PaddingX = 7f, PaddingY = 0f,
    };

    private string MpmRowSub(int i)
    {
        if (MpmRowAt(i) is not { } b) return "";
        if (b != _mpmSubFor[i] || _mpmSubGen[i] != _msLangGen)
        {
            _mpmSubFor[i] = b;
            _mpmSubGen[i] = _msLangGen;
            _mpmSubText[i] = b.Names.Length > 1 ? LF("ms.mon.subN", Inv(b.ModelId), Inv(b.Names.Length)) : LF("ms.mon.sub", Inv(b.ModelId));
        }
        return _mpmSubText[i];
    }

    // "Body 1001 · 6 names ·" + tag (or "not tried yet"), or a one-line note in its place. Fixed 16 px either way.
    private HudElement MpmSubLine(int i) => new RowElement(new HudElement[]
    {
        new SpacerElement(0f, MpmTagH),
        new ConditionalElement(() => MpmRowNote(i) == 0,
            new RowElement(new HudElement[]
            {
                new TextElement(() => MpmRowSub(i), Color: () => MutedColor(), NoWrap: true, FontSize: 11),
                new ConditionalElement(() => MpmRowTag(i) != MpmTag.Unknown,
                    MpmTagChip(i),
                    new TextElement(() => L("ms.mon.tag.untried"), Color: () => MutedColor(), NoWrap: true, FontSize: 11)),
            }, Gap: 4f),
            new TextElement(() => MpmRowNoteText(i), Color: () => MpmRowNoteColor(i), NoWrap: true, FontSize: 11) { Ellipsize = true }),
    }, Gap: 0.01f);

    private ColorRgba MpmTileNeutralText() => EnsureContrast(TextColor(), MpTileDdFill(), PillMinContrast);

    private string MpmAddLabel(int i) =>
        MpMonBusy && _mpMon?.Body is { } b && MpmRowAt(i) is { } r && b.ModelId == r.ModelId ? "…" : L("ms.mon.add");

    private void MpmAddRow(int i)
    {
        if (MpmRowAt(i) is { } b) MpmAdd(b);
    }

    private HudElement MpmAddPill(int i)
    {
        const float w = MpmAddW - MpPillInset;   // label box: a house pill is label + 24
        return new ConditionalElement(() => MpmCanAdd && MpmRowAt(i) != null && MpmRowTag(i) != MpmTag.Cant,
            new ConditionalElement(() => _mpmOffset + i == 0,
                PrimaryButton(() => L("ms.mon.add"), () => MpmAddRow(i), w),
                PillButton(() => L("ms.mon.add"), MpTileDdFill, MpmTileNeutralText, () => MpmAddRow(i), w)),
            RecessedButton(() => MpmAddLabel(i), TileColor, w));
    }

    // Pool element = Column[40 px tile, 2 px spacer] (house R15: the VirtualList slot stretches its child, so the gap must
    // be part of the element). The 40 px height strut sits in the pill's cell beside the 28 px pill.
    private HudElement MpmRow(int i) => new ColumnElement(new HudElement[]
    {
        new BubbleElement(new RowElement(new HudElement[]
        {
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(() => MpmRowAt(i)?.Name ?? "", Color: () => TextColor(), NoWrap: true, FontSize: 13)
                    { Bold = true, Ellipsize = true },
                MpmSubLine(i),
            }, Gap: 1f), Weight: 1f),
            new CellElement(new RowElement(new HudElement[] { new SpacerElement(0f, MpmRowH), MpmAddPill(i) }, Gap: 0.01f),
                Width: MpmAddW),
        }, Gap: MpRowGap))
        {
            FillColorFn = () => MpmRowFill(i), CornerRadius = 6f, PaddingX = MpmTilePadX, PaddingY = 0f,
        },
        new SpacerElement(0f, MpmRowGap),
    }, Gap: 0.01f);
}
