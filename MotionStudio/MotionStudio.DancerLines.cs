using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the lower lines of a dancer card (prototype §4 / §5c / §6). Each is a 28 px line under line 1, shown only
// when it applies (a Conditional with no Else leaves the column, gap included — WindowBuilder-Patterns):
//
//   layer line k (0..2)   muted "+" · ComboBox "Face / lip" (k = 0) / "Extra" (k ≥ 1) · ＋ (line 0 only, while < 3 lines
//                         and no empty line waits) · ✕ (removes THAT layer). Rows: "From the dance file" (= no layer)
//                         first, then the selected song's face / lip files, then its other .vmd (no other songs).
//                         An empty line (after "+ Add a file" / ＋) shows the placeholder "from the dance file" until a
//                         pick: a file adds the layer, "From the dance file" just closes the line again.
//   "+ Add a file"        muted, clickable, when the dancer has no layer line and no T-pose hint (§6c: the hint takes its
//                         place) — so the usual card is always two lines.
//   T-pose hint (§6)      the dance file's first-key arm angle says T-pose (Vmd/TposeRule.cs, > 75°) or its fix is on:
//                         amber "Arms may sink into the body" + Caution "Fix arms" + "?" → after: green check "Arms fixed ·
//                         tilted N°" + Neutral "Undo" + "?"; the card flashes green ~1 s. Never applies by itself. The fix
//                         belongs to the FILE (every dancer using it), the same switch as the Motion fixes T-pose chip.
//   unreadable (§5c)      red "Couldn't read this file · pick another one" when the dance or a layer can't be read.
//
// MsCardLayout packs which of these show into the RowRevision the variable-height list re-measures on (.Dancers.cs).
internal sealed partial class MotionStudio
{
    private const float MsSubW = MsLabelW, MsFixW = 96f, MsFixFlashSec = 1f;
    private static readonly ColorRgba MsAmber = Rgb(0xffcc73);
    // What a lower line has right of its sub cell (361), and the layer combo's share of it after ＋ and ✕ (293). Passed as
    // the combo Width: its caption box is a fixed Width − 24 cell that a weighted parent does NOT stretch (fw
    // Dropdown.Pill.cs), so a small Width left the caption cut short and centred in a wide pill.
    private const float MsCardFillW = MsCardW - 2f * MsCardPadX - MsSubW - MsCardRowGap;
    private const float MsLayerComboW = MsCardFillW - 2f * MsIconW - 2f * MsCardRowGap;

    private readonly MsCap[] _msLayerCap = MsCaps(MsDancerPool * MsMaxLayers);
    private readonly bool[] _msAddHover = new bool[MsDancerPool];
    private readonly bool[] _msLayerXHover = new bool[MsDancerPool * MsMaxLayers];
    private readonly MpDancer?[] _msLayerXFor = new MpDancer?[MsDancerPool * MsMaxLayers];
    private MpDancer? _msFixFlash;      // the card that pressed "Fix arms" (flash by dancer identity, R13)
    private float _msFixFlashAt = -100f;

    // ── per-dancer line layout ────────────────────────────────────────────────────────────────────────────────────
    private static int MsLayerLines(MpDancer d) =>
        Math.Min(MsMaxLayers, d.Layers.Count + (d.UiAddLine && d.Layers.Count < MsMaxLayers ? 1 : 0));

    private bool MsHintShown(MpDancer d) => d.Motion is { } f && (MsLooksTpose(f, out _) || MsTposeOn(f));

    private static bool MsBadFile(MpDancer d)
    {
        if (d.Motion?.Last == MpBad) return true;
        foreach (var l in d.Layers) if (l.Last == MpBad) return true;
        return false;
    }

    private bool MsAddLineShown(MpDancer d) => MsLayerLines(d) == 0 && !MsHintShown(d);

    private long MsCardLayout(MpDancer d) =>
        (long)MsLayerLines(d) | (MsHintShown(d) ? 4L : 0) | (MsBadFile(d) ? 8L : 0) | (MsAddLineShown(d) ? 16L : 0);

    private MpDancer? MsRowDancer(int r) => MpDancerAt(MpRowSlot(r));

    private ColorRgba MsCardFill(int slot)
    {
        var d = MpDancerAt(slot);
        bool flash = MpMoveFlashing(slot) || (d != null && d == _msFixFlash && MpNow - _msFixFlashAt < MsFixFlashSec);
        return flash ? Over(StatusOn with { A = 0.22f }, TileColor()) : TileColor();
    }

    // ── layer lines ───────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MsLayerLine(int r, int k) => new ConditionalElement(
        () => MsRowDancer(r) is { } d && k < MsLayerLines(d),
        new RowElement(new HudElement[]
        {
            MsSubCell(() => "+"),
            new CellElement(new ConditionalElement(() => MsRowDancer(r) is { } d && k < d.Layers.Count,
                MsPicker(() => MsLayerCombo().Rows, () => MsLayerCaption(r, k),
                    () => MsComboIndexOf(MsLayerCombo(), MsRowDancer(r) is { } d && k < d.Layers.Count ? d.Layers[k] : null),
                    i => MsLayerPick(r, k, i), MsLayerComboW),
                MsPicker(() => MsLayerCombo().Rows, () => MsLayerPlaceholder(k), () => 0, i => MsLayerPick(r, k, i),
                    MsLayerComboW, placeholder: true)), Weight: 1f),
            new ConditionalElement(() => k == 0 && MsRowDancer(r) is { } d && MsLayerLines(d) < MsMaxLayers && !d.UiAddLine,
                MsPlusButton(r), new SpacerElement(MsIconW, MsLineH)),
            new ConditionalElement(() => MsRowDancer(r) is { } d && k < d.Layers.Count,
                MsXButton(() => MsLayerXHovered(r, k), over => { int i = r * MsMaxLayers + k; _msLayerXHover[i] = over; _msLayerXFor[i] = MsRowDancer(r); },
                    () => MsSetLayer(MpRowSlot(r), k, null)),
                new SpacerElement(MsIconW, MsLineH)),
        }, Gap: MsCardRowGap));

    private HudElement MsSubCell(Func<string> text) => new CellElement(new RowElement(new HudElement[]
    {
        new SpacerElement(0f, MsLineH),
        new TextElement(text, Color: () => MutedColor(), Width: MsSubW - 4f, Align: TextAlign.Right, NoWrap: true),
    }, Gap: 0.01f), Width: MsSubW);

    private bool MsLayerXHovered(int r, int k)
    {
        int i = r * MsMaxLayers + k;
        var d = MsRowDancer(r);
        if (d != _msLayerXFor[i]) { _msLayerXFor[i] = d; _msLayerXHover[i] = false; }
        return _msLayerXHover[i];
    }

    private static string MsLayerPrefix(int k) => k == 0 ? "ms.layer.face" : "ms.layer.extra";

    private string MsLayerCaption(int r, int k)
    {
        var d = MsRowDancer(r);
        string name = d != null && k < d.Layers.Count ? d.Layers[k].Name : "";
        return MsCaption(_msLayerCap[r * MsMaxLayers + k], MsLayerPrefix(k), name);
    }

    // "Face / lip  from the dance file" (drawn muted + regular: CaptionIsPlaceholder) — rebuilt per language / theme.
    private readonly string[] _msLayerPh = new string[2];
    private int _msLayerPhGen = int.MinValue;

    private string MsLayerPlaceholder(int k)
    {
        if (_msLayerPhGen != _msListGen)
        {
            _msLayerPhGen = _msListGen;
            for (int i = 0; i < 2; i++) _msLayerPh[i] = L(i == 0 ? "ms.layer.face" : "ms.layer.extra") + "  " + L("ms.layer.fromDance");
        }
        return _msLayerPh[k == 0 ? 0 : 1];
    }

    private void MsLayerPick(int r, int k, int i)
    {
        var d = MsRowDancer(r);
        if (d == null || !MsComboPick(_msLayerRows, i, out var f)) return;
        int slot = MpRowSlot(r);
        if (f == null) { if (k < d.Layers.Count) MsSetLayer(slot, k, null); }   // "From the dance file" = no layer
        else MsSetLayer(slot, k, f);
        d.UiAddLine = false;
    }

    // ＋ = one more (empty) layer line; the file comes from its combo.
    private HudElement MsPlusButton(int r) => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MsIconW),
            new TextElement(() => "+", Color: () => NeutralText(), Width: MsIconW, Align: TextAlign.Center, NoWrap: true,
                FontSize: 15) { Bold = true, CenterGlyphs = true },
        }, Gap: 0.01f, Justify: RowJustify.Center),
        OnClick: () => { if (MsRowDancer(r) is { } d && d.Layers.Count < MsMaxLayers) d.UiAddLine = true; })
        { Bare = true, OnHover = over => _msAddHover[r] = over })
    {
        FillColorFn = () => _msAddHover[r] ? Over(TextColor() with { A = 0.08f }, MpTileDdFill()) : MpTileDdFill(),
        CornerRadius = RoundRadius(MsIconW), PaddingX = 0f, PaddingY = 0f,
    };

    // ── "+ Add a file (face, lip or hands)" ───────────────────────────────────────────────────────────────────────
    // The text gets the line's whole width explicitly: inside the Selectable's own Row nothing stretches it, and a plain
    // ellipsized text with no Width settled on its first cut ("+ Add a file (f…") with the rest of the line empty.
    private HudElement MsAddFileLine(int r) => new ConditionalElement(() => MsRowDancer(r) is { } d && MsAddLineShown(d),
        new RowElement(new HudElement[]
        {
            MsSubCell(() => ""),
            new CellElement(new SelectableElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, MsLineH),
                    new TextElement(() => L("ms.layer.add"), Color: () => _msAddLineHover[r] ? TextColor() : MutedColor(),
                        Width: MsCardFillW, NoWrap: true) { Ellipsize = true },
                }, Gap: 0.01f),
                OnClick: () => { if (MsRowDancer(r) is { } d) d.UiAddLine = true; })
                { Bare = true, OnHover = over => _msAddLineHover[r] = over }, Weight: 1f),
        }, Gap: MsCardRowGap));

    private readonly bool[] _msAddLineHover = new bool[MsDancerPool];

    // ── T-pose hint ───────────────────────────────────────────────────────────────────────────────────────────────
    private bool MsRowTposeOn(int r) => MsRowDancer(r)?.Motion is { } f && MsTposeOn(f);

    private void MsFixArms(int r, bool on)
    {
        if (MsRowDancer(r) is not { Motion: { } f } d) return;
        MsSetTpose(f, on);   // re-prepares that file; dancers pick it up at the next Play all (MotionStudio.Fixes.cs)
        if (on) { _msFixFlash = d; _msFixFlashAt = MpNow; }
    }

    // "Arms fixed · tilted 40°" — rebuilt when the angle or the language changes.
    private int _msFixedDeg = int.MinValue, _msFixedGen = int.MinValue;
    private string _msFixedText = "";

    private string MsFixedText()
    {
        int deg = (int)_mpfAngleUi;
        if (deg != _msFixedDeg || _msFixedGen != _msLangGen)
        {
            _msFixedDeg = deg; _msFixedGen = _msLangGen;
            _msFixedText = LF("ms.tpose.fixed", Inv(deg));
        }
        return _msFixedText;
    }

    private ColorRgba MsCautionFill() => Over(MsAmber with { A = 0.22f }, TileColor());

    // The hint's text room: the line after the Fix / Undo pill and the "?" (229); the green line also gives up the check.
    private const float MsHintTextW = MsCardFillW - MsFixW - MpfHelpSize - 2f * MsCardRowGap;

    private HudElement MsTposeLine(int r)
    {
        const float lw = MsFixW - MpPillInset;
        return new ConditionalElement(() => MsRowDancer(r) is { } d && MsHintShown(d),
            new RowElement(new HudElement[]
            {
                MsSubCell(() => ""),
                new CellElement(new ConditionalElement(() => MsRowTposeOn(r),
                    new RowElement(new HudElement[]
                    {
                        new SpacerElement(0f, MsLineH),
                        MsCheck(() => true),
                        new CellElement(new TextElement(MsFixedText, Color: () => StatusOn,
                            Width: MsHintTextW - MsCheckUnits - 2f - 2f, NoWrap: true) { Ellipsize = true }, Weight: 1f),
                    }, Gap: 2f),
                    new RowElement(new HudElement[]
                    {
                        new SpacerElement(0f, MsLineH),
                        new CellElement(new TextElement(() => L("ms.tpose.hint"),
                            Color: () => EnsureContrast(MsAmber, TileColor(), PillMinContrast), Width: MsHintTextW, NoWrap: true)
                            { Ellipsize = true }, Weight: 1f),
                    }, Gap: 0.01f)), Weight: 1f),
                MpPillCell(new ConditionalElement(() => MsRowTposeOn(r),
                    PillButton(() => L("ms.tpose.undo"), MpTileDdFill, () => EnsureContrast(TextColor(), MpTileDdFill(), PillMinContrast),
                        () => MsFixArms(r, false), lw),
                    PillButton(() => L("ms.tpose.fix"), MsCautionFill,
                        () => EnsureContrast(MsAmber, MsCautionFill(), PillMinContrast), () => MsFixArms(r, true), lw)), MsFixW),
                MpfHelpButton(MsHelpTposeId0 + r, "ms.tpose.help.title", "ms.tpose.help.sub", "ms.tpose.help.body"),
            }, Gap: MsCardRowGap));
    }

    // ── unreadable file ───────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MsBadFileLine(int r) => new ConditionalElement(() => MsRowDancer(r) is { } d && MsBadFile(d),
        new RowElement(new HudElement[]
        {
            MsSubCell(() => ""),
            new CellElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MsLineH),
                new TextElement(() => L("ms.card.bad"), Color: () => ErrorText, Width: MsCardFillW, NoWrap: true) { Ellipsize = true },
            }, Gap: 0.01f), Weight: 1f),
        }, Gap: MsCardRowGap));
}
