using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Clone player" MATCHES panel (MotionStudio.CloneWindow.cs): a VirtualList of 44 px tiles + 2 px gap, 5 rows of
// height (228), scrolling past 5. Row = 36 px avatar (MotionStudio.CloneAvatar.cs) · bold name over a muted
// "UID <showId> · <class> · Lv <n>" (weighted cell, both
// ellipsized) + a 72 px "Add" pill (first match Primary, the rest Neutral on the tile). The pill turns recessed "…" on the
// row being added and recessed "Add" everywhere while another add runs, the stage is full, or the group loads. Feedback by
// match identity (a new search or a scroll never moves it to another row): added → tile green ~1 s and the sub-line
// "Added as Copy N" ~3 s; failed → red sub-line until the next add or search.
// With no rows the panel shows one centred muted line (empty / Searching… / No player found / Search failed) in a box of
// the list's height, so the window never changes size. Pooled rows read cached strings only: the localized sub-line
// "UID <showId> · <class> · Lv <n>" (ms.clone.sub) is cached per pool slot by (match, language).
internal sealed partial class MotionStudio
{
    private const float MpcRowH = 44f, MpcRowGap = 2f, MpcRowPitch = MpcRowH + MpcRowGap;
    private const int   MpcRows = 5, MpcPool = MpcRows + 3;
    private const float MpcListH = MpcRows * MpcRowPitch - MpcRowGap;   // 228: ends flush with a tile
    private const float MpcTilePadX = 8f;

    private int _mpcOffset;
    private bool _mpcScrollReset;
    private readonly MpMatch?[] _mpcSubFor = new MpMatch?[MpcPool];
    private readonly int[] _mpcSubGen = new int[MpcPool];
    private readonly string[] _mpcSubText = new string[MpcPool];

    private HudElement MpcMatchesBody()
    {
        var pool = new HudElement[MpcPool];
        for (int i = 0; i < pool.Length; i++) pool[i] = MpcRow(i);
        return new ConditionalElement(() => _mpMatches.Count > 0,
            new VirtualListElement(Count: () => _mpMatches.Count, RowHeight: MpcRowPitch, Pool: pool,
                OnWindow: first => _mpcOffset = first, Height: MpcListH)
            { ResetScroll = () => { if (!_mpcScrollReset) return false; _mpcScrollReset = false; return true; } },
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MpcListH),   // the list's height
                new TextElement(() => _mpcMsg, Color: () => MutedColor(), Width: MpcInnerW - 20f, Align: TextAlign.Center,
                    NoWrap: true) { Ellipsize = true },
            }, Gap: 0.01f, Justify: RowJustify.Center));
    }

    private MpMatch? MpcRowAt(int i)
    {
        int k = _mpcOffset + i;
        return k >= 0 && k < _mpMatches.Count ? _mpMatches[k] : null;
    }

    private bool MpcRowDone(int i, float within)
    {
        var m = MpcRowAt(i);
        return m != null && m == _mpcDoneFor && MpNow - _mpcDoneAt < within;
    }

    private string MpcRowSub(int i)
    {
        var m = MpcRowAt(i);
        if (m == null) return "";
        if (m == _mpcFailFor) return MpcFailSub;
        if (MpcRowDone(i, MpcAddedNoteSec)) return _mpcDoneSub;
        if (m != _mpcSubFor[i] || _mpcSubGen[i] != _msLangGen)
        {
            _mpcSubFor[i] = m;
            _mpcSubGen[i] = _msLangGen;
            _mpcSubText[i] = LF("ms.clone.sub", m.ShowId, m.ClassName, Inv(m.Level));
        }
        return _mpcSubText[i];
    }

    private ColorRgba MpcRowSubColor(int i)
    {
        var m = MpcRowAt(i);
        if (m != null && m == _mpcFailFor) return ErrorText;
        return MpcRowDone(i, MpcAddedNoteSec) ? StatusOn : MutedColor();
    }

    private ColorRgba MpcRowFill(int i) =>
        MpcRowDone(i, MpcAddedFlashSec) ? Over(StatusOn with { A = 0.22f }, TileColor()) : TileColor();

    // Neutral composed on the TILE (as the STAGE row controls, MpTileDdFill) — Neutral-on-panel reads off on a tile.
    private ColorRgba MpcTileNeutralText() => EnsureContrast(TextColor(), MpTileDdFill(), PillMinContrast);

    private string MpcAddLabel(int i)
    {
        var j = _mpCloneJob;
        return j != null && j.Match == MpcRowAt(i) ? "…" : L("ms.clone.add");
    }

    private void MpcAddRow(int i)
    {
        if (MpcRowAt(i) is { } m) MpcAdd(m);   // MotionStudio.Clone.cs
    }

    private HudElement MpcAddPill(int i)
    {
        const float w = MpcAddW - MpPillInset;   // label box: a house pill is label + 24
        return new ConditionalElement(() => MpcCanAdd && MpcRowAt(i) != null,
            new ConditionalElement(() => _mpcOffset + i == 0,
                PrimaryButton(() => L("ms.clone.add"), () => MpcAddRow(i), w),
                PillButton(() => L("ms.clone.add"), MpTileDdFill, MpcTileNeutralText, () => MpcAddRow(i), w)),
            RecessedButton(() => MpcAddLabel(i), TileColor, w));
    }

    // Pool element = Column[44 px tile, 2 px spacer] (house R15: the VirtualList slot stretches its child, so the gap must
    // be part of the element). The 44 px height strut sits in the pill's cell beside the 28 px pill.
    private HudElement MpcRow(int i) => new ColumnElement(new HudElement[]
    {
        new BubbleElement(new RowElement(new HudElement[]
        {
            MpcAvatarCell(i),   // 36×36 portrait, r8 (MotionStudio.CloneAvatar.cs)
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(() => MpcRowAt(i)?.Name ?? "", Color: () => TextColor(), NoWrap: true, FontSize: 13)
                    { Bold = true, Ellipsize = true },
                new TextElement(() => MpcRowSub(i), Color: () => MpcRowSubColor(i), NoWrap: true, FontSize: 11) { Ellipsize = true },
            }, Gap: 1f), Weight: 1f),
            new CellElement(new RowElement(new HudElement[] { new SpacerElement(0f, MpcRowH), MpcAddPill(i) }, Gap: 0.01f),
                Width: MpcAddW),
        }, Gap: MpRowGap))
        {
            FillColorFn = () => MpcRowFill(i), CornerRadius = 6f, PaddingX = MpcTilePadX, PaddingY = 0f,
        },
        new SpacerElement(0f, MpcRowGap),
    }, Gap: 0.01f);
}
