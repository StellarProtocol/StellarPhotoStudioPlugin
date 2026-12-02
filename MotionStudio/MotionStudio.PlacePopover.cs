using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the PLACE POPOVER (approved prototype ms-place-copy.html §2): the house help-popover frame (GlassMenu, no
// title bar, the whole frame drags, width 360 — Stellar-Design-Language.md "Help popover", same build as .FixesTip.cs):
//   header   32 px accent tile with the white move glyph · bold copy name over muted "DANCERS · PLACE" · round ✕
//   POSITION "from its spot": [X side] [Z forward] [Y height] sliders, signed readouts "+1.20 m"
//   FACING   [Turn] slider "+45°" + chips −90° · 180° · +90° · Face me · Face camera
//   pills    ✓ Done (Primary) · To me · Reset
//   hint     the gizmo how-to, muted, under the pills (the prototype drew it in the world; a toolkit text there would need
//            our own font on the overlay canvas — the popover line uses the framework font + catalog, see the report)
// Slider labels (user addendum 12-02): a bold axis letter in its gizmo colour (X red / Z blue / Y green — the same colours
// as the in-world arrows, Place/PlaceGizmo.cs) + the localized word; Turn has no letter. Letters are not localized.
// Sliders are the house small square knob (SquareHandle, 14). Values: MotionStudio.Place.cs (5 Hz while the gizmo drags).
// CAMERA BASE twin (approved prototype ms-place-camera.html): its own window from the same builder (BuildPlaceRoot(cam)):
// camera glyph tile, "Camera base" / "CAMERA · PLACE", "from your spot", the CAMERA-panel ranges, FACING = Turn + the three
// degree chips only, pills Done · Reset (no "To me" — the base is always measured from your spot at Play all).
// Placement: beside the card (left of it, else right of the clicked icon), clamped to the canvas; the camera popover right
// of the Motion Studio window (beside the CAMERA panel), else left of it. OnClickWithRect is SCREEN
// px, SetRect takes CANVAS units; the first-ever open mounts after our SetRect → re-asserted for a few frames (.FixesTip.cs).
internal sealed partial class MotionStudio
{
    private const float PlPopW = 360f, PlPopInner = PlPopW - 24f, PlPanelInner = PlPopInner - 20f;   // 336 / 316
    private const float PlTile = 32f, PlTileGlyph = 20f, PlCloseW = 24f;
    private const float PlLabelW = 74f, PlValueW = 60f, PlRowGap = 8f, PlLetterW = 11f;
    private const float PlSliderW = PlPanelInner - PlLabelW - PlValueW - 2f * PlRowGap;            // 166
    // Chips (bold 12 ≈ 6.8 px / Latin char, 12 / CJK, + 8): Face me 80 ("Hadap aku" ≈ 69, "自分を向く" ≈ 68), Face camera 80
    // ("Face camera" ≈ 80, "カメラを向く" ≈ 80, "Hadap kamera" ≈ 90 → ellipsized by a few px; the tightest locale).
    private const float PlChipGap = 6f, PlDegChipW = 44f, PlFaceMeW = 80f;
    private const float PlFaceCamW = PlPanelInner - 3f * PlDegChipW - PlFaceMeW - 4f * PlChipGap;  // 80
    // Pill cells sized for the longest locale (bold 13 ≈ 7.5 px / Latin char, 13 / CJK; label box = cell − 24): Done label 56
    // ("Selesai" ≈ 53, + the check), To me 110 ("Sa tabi ko" ≈ 75, "自分の所へ" ≈ 65), Reset 90 ("リセット" ≈ 52, "I-reset" ≈ 53).
    private const float PlDoneLabelW = 56f, PlToMeW = 110f, PlResetW = 90f;

    private IWindowControl? _plPop, _plCamPop, _plPopFor;   // copy popover, camera base popover, the one being placed
    private WindowRect _plPopRect;
    private int _plPopTicks, _plPopBudget;
    private bool _plPopSub, _plCloseHover;
    private string _plHintFor = "", _plHint = "";
    private int _plHintGen = -1;

    private void InitMpPlace()
    {
        IWindowControl w = null!;
        w = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          "photostudio.motionstudio.place",
                Title:       _loc.T("ms.place.sub"),
                DefaultRect: new WindowRect(MathF.Min(2100f, 2540f - PlPopW), 20f, PlPopW, 0f),
                Category:    WindowCategory.Tools,
                Style:       WindowPanelStyle.GlassMenu)
            { Draggable = true, Closable = true, StartVisible = false, ShowTitleBar = false, ShouldRender = MpInWorld },
            Root: BuildPlaceRoot(cam: false),
            OnClose: () => MpPlaceExit("popover closed")));
        _windows.Add(w);
        _plPop = w;
        var c = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          "photostudio.motionstudio.placecam",
                Title:       _loc.T("ms.place.camTitle"),
                DefaultRect: new WindowRect(MathF.Min(2100f, 2540f - PlPopW), 20f, PlPopW, 0f),
                Category:    WindowCategory.Tools,
                Style:       WindowPanelStyle.GlassMenu)
            { Draggable = true, Closable = true, StartVisible = false, ShowTitleBar = false, ShouldRender = MpInWorld },
            Root: BuildPlaceRoot(cam: true),
            OnClose: () => MpPlaceExit("popover closed")));
        _windows.Add(c);
        _plCamPop = c;
    }

    private bool MpPlacePopShown => (_plCamBase ? _plCamPop : _plPop)?.IsShown == true;

    // `at` = the clicked move icon, screen px. Opening from hidden lands on top by itself (Rule 5); switching copies while it
    // is open re-anchors it and fronts it (the click activated the Motion Studio window above it — house recipe).
    private void MpPlaceOpenPopover(WindowRect at, bool switching, bool cam)
    {
        var pop = cam ? _plCamPop : _plPop;
        if (pop == null) return;
        var fw = _services.Framework;
        float k = fw.ScreenWidth > 0 && fw.CanvasWidth > 1f ? fw.CanvasWidth / fw.ScreenWidth : 1f;   // screen px → canvas
        float bx = at.X * k, by = at.Y * k, bw = at.Width * k;
        float cw = fw.CanvasWidth > 1f ? fw.CanvasWidth : fw.ScreenWidth;
        float ch = fw.CanvasHeight > 1f ? fw.CanvasHeight : fw.ScreenHeight;
        float x;
        if (cam)
        {
            float winRight = bx + bw + 10f + 12f;                                    // CAMERA panel pad + GlassMenu inset
            x = winRight + 12f;                                                      // beside the window, on its right
            if (x + PlPopW > cw - 10f) x = winRight - MsWinW - 12f - PlPopW;        // no room: left of the window
        }
        else
        {
            float cardLeft = bx + bw + MsCardPadX + MsCardRowGap + MsIconW - MsCardW;   // the icon sits left of the ✕ slot
            x = cardLeft - 12f - PlPopW;                                                 // beside the card, on its left
            if (x < 10f) x = bx + bw + MsCardRowGap + MsIconW + 24f;                    // no room: right of the card's ✕
        }
        x = Math.Clamp(x, 10f, MathF.Max(10f, cw - PlPopW - 10f));
        float y = Math.Clamp(by - 12f, 10f, MathF.Max(10f, ch - 520f));
        _plPopRect = new WindowRect(x, y, PlPopW, 0f);
        bool wasShown = pop.IsShown;
        _plPopFor = pop;
        pop.SetVisible(true);
        pop.SetRect(_plPopRect);
        if (switching && wasShown) pop.BringToFront();
        _plPopTicks = 4;
        _plPopBudget = 30;
        if (!_plPopSub) { _services.Framework.Update += MpPlacePopTick; _plPopSub = true; }
    }

    private void MpPlacePopTick(float _)
    {
        var pop = _plPopFor;
        if (pop == null || --_plPopBudget < 0 || _plPopTicks <= 0) { MpPlacePopUnsub(); return; }
        if (!pop.IsShown) return;   // first open: not mounted yet
        pop.SetRect(_plPopRect);
        _plPopTicks--;
    }

    private void MpPlacePopUnsub()
    {
        if (_plPopSub) { try { _services.Framework.Update -= MpPlacePopTick; } catch { } }
        _plPopSub = false;
    }

    private void MpPlaceHidePopover()
    {
        MpPlacePopUnsub();
        _plPop?.SetVisible(false);
        _plCamPop?.SetVisible(false);
    }

    private string MpPlName() => _plCamBase ? L("ms.place.camTitle") : _plD is { } d ? MpRowName(MpSlotOf(d)) : "";

    private string MpPlHint()
    {
        string n = MpPlName();
        if (_plHintGen != _msLangGen || !ReferenceEquals(n, _plHintFor))
        {
            _plHintGen = _msLangGen; _plHintFor = n;
            _plHint = LF("ms.place.hint", n);
        }
        return _plHint;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // cam: the camera base popover (its own window, same layout + handlers; ranges / chips / pills per the prototype).
    private HudElement BuildPlaceRoot(bool cam) => new ColumnElement(new HudElement[]
    {
        new RowElement(new HudElement[]
        {
            AccentIconBox(cam ? MpCamHeadPng : MpMoveHeadPng, PlTile, (int)PlTileGlyph),
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(MpPlName, Color: () => TextColor(), NoWrap: true, FontSize: 14) { Bold = true, Ellipsize = true },
                new TextElement(() => MsUpper(L(cam ? "ms.place.camSub" : "ms.place.sub")), Color: () => MutedColor(), NoWrap: true, FontSize: 11)
                    { Bold = true, Ellipsize = true },
            }, Gap: 1f), Weight: 1f),
            new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, PlCloseW),
                    new TextElement(() => "✕", Color: () => _plCloseHover ? TextColor() : MutedColor(), Width: PlCloseW,
                        Align: TextAlign.Center, NoWrap: true),
                }, Gap: 0.01f, Justify: RowJustify.Center),
                OnClick: () => MpPlaceExit("✕")) { Bare = true, OnHover = over => _plCloseHover = over })
            {
                FillColorFn = () => _plCloseHover ? Menu.MenuText with { A = 0.10f } : Transparent,
                CornerRadius = RoundRadius(PlCloseW), PaddingX = 0f, PaddingY = 0f,
            },
        }, Gap: 10f),
        SectionPanel(() => L("ms.place.position"), () => L(cam ? "ms.place.fromYou" : "ms.place.fromSpot"),
            MpPlSlider(PlSide, "X", PlaceAxisX, "ms.place.side", cam ? MsCamSideMax : PlaceMath.SideMax),
            MpPlSlider(PlFwd, "Z", PlaceAxisZ, "ms.place.forward", cam ? MsCamFwdMax : PlaceMath.FwdMax),
            MpPlSlider(PlUp, "Y", PlaceAxisY, "ms.place.height", cam ? MsCamHeightMax : PlaceMath.UpMax)),
        SectionPanel(() => L("ms.place.facing"), null,
            MpPlSlider(PlTurn, null, default, "ms.place.turn", PlaceMath.TurnMax),
            new RowElement(cam
                ? new HudElement[] { MpPlDegChip(-90), MpPlDegChip(180), MpPlDegChip(90) }
                : new HudElement[]
                {
                    MpPlDegChip(-90), MpPlDegChip(180), MpPlDegChip(90),
                    MpPlChip(() => L("ms.place.faceMe"), PlFaceMeW, MpPlaceFaceMe),
                    MpPlChip(() => L("ms.place.faceCam"), PlFaceCamW, MpPlaceFaceCamera),
                }, Gap: PlChipGap)),
        new RowElement(cam
            ? new HudElement[] { MpPlDoneButton(), NeutralButton(() => L("ms.place.reset"), MpPlaceReset, PlResetW - MpPillInset) }
            : new HudElement[]
            {
                MpPlDoneButton(),
                NeutralButton(() => L("ms.place.toMe"), MpPlaceToMe, PlToMeW - MpPillInset),
                NeutralButton(() => L("ms.place.reset"), MpPlaceReset, PlResetW - MpPillInset),
            }, Gap: 6f),
        new TextElement(MpPlHint, Color: () => MutedColor(), FontSize: 12),
    }, Gap: 8f);

    // One slider row: [letter + word] (fixed label column) · slider · right-aligned signed value (steady baseline).
    private HudElement MpPlDegChip(int deg) =>
        MpPlChip(() => deg == 180 ? "180°" : deg < 0 ? "-90°" : "+90°", PlDegChipW, () => MpPlaceTurnBy(deg));

    private HudElement MpPlSlider(int axis, string? letter, ColorRgba letterColor, string wordKey, double range)
    {
        float min = -(float)range, max = (float)range;
        var steady = new MsSteadyText();
        var word = new TextElement(() => L(wordKey), Color: () => TextColor(), NoWrap: true, FontSize: 12) { Bold = true, Ellipsize = true };
        HudElement label = letter == null
            ? new RowElement(new HudElement[] { new SpacerElement(0f, PillHeight), word }, Gap: 0.01f)
            : new RowElement(new HudElement[]
            {
                new SpacerElement(0f, PillHeight),
                new TextElement(() => letter, Color: () => EnsureContrast(letterColor, PanelColor(), 3f), Width: PlLetterW,
                    NoWrap: true, FontSize: 12) { Bold = true },
                word,
            }, Gap: 3f);
        return new RowElement(new HudElement[]
        {
            new CellElement(label, Width: PlLabelW),
            new CellElement(new SliderElement(() => MpPlShown(axis), v => MpPlaceSet(axis, v), min, max)
                { SquareHandle = true, HandleSize = 14f, Width = PlSliderW }, Width: PlSliderW),
            new CellElement(new TextElement(() => MsSteady(steady, MpPlReadout(axis), right: true), Color: () => TextColor(),
                Width: PlValueW, Align: TextAlign.Right, NoWrap: true, FontSize: 12) { Bold = true }, Width: PlValueW),
        }, Gap: PlRowGap);
    }

    // Action chip (prototype .chip): bold 12 on the Neutral fill, 24 high, fixed cell for the longest locale.
    private HudElement MpPlChip(Func<string> label, float width, Action click) => ChipPill(
        new TextElement(label, Color: () => NeutralText(), Align: TextAlign.Center, NoWrap: true, FontSize: 12)
            { Bold = true, CenterCaps = true, Ellipsize = true },
        NeutralFill, width, click);

    // ✓ Done: Primary pill with the pre-drawn check (the "✓" character isn't in the UI font) before the label.
    private HudElement MpPlDoneButton() => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(PillPadX, PillStrutHeight),
            new CellElement(new RowElement(new HudElement[]
            {
                new ImageElement(MsCheckPng, (int)MsCheckUnits, (int)MsCheckUnits) { Live = true, Tint = () => PrimaryText() },
            }, Gap: 0.01f, Justify: RowJustify.Center), Width: MsCheckUnits + 2f),
            new TextElement(() => L("ms.place.done"), Color: () => PrimaryText(), Width: PlDoneLabelW, Align: TextAlign.Center,
                NoWrap: true, FontSize: 13) { Bold = true, CenterCaps = true, Ellipsize = true },
            new SpacerElement(PillPadX, PillStrutHeight),
        }, Gap: 2f, Justify: RowJustify.Center), OnClick: () => MpPlaceExit("Done")))
    {
        FillColorFn = () => PrimaryFill(), PaddingX = 0f, PaddingY = 0f, CornerRadius = RoundRadius(PillHeight),
    };

    // ── move glyph (card button 16 units, header tile 20 units), pre-drawn 16 / 20 / 24 / 32 px ─────────────────
    // (tools/icons/gen-move-icon.py). Units × the live canvas→screen scale picks the smallest bitmap ≥ it (±0.05 px), else
    // the largest. Cached until the scale changes, so the Live image gets the SAME array back.
    private static readonly int[] MpMoveSizes = { 16, 20, 24, 32 };
    private readonly float[] _mpMoveScale = { -1f, -1f };
    private readonly byte[]?[] _mpMovePicked = new byte[]?[2];

    private byte[]? MpMovePng() => MpMovePick(0, 16f);
    private byte[]? MpMoveHeadPng() => MpMovePick(1, PlTileGlyph);

    private byte[]? MpMovePick(int slot, float units)
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpMoveScale[slot] && _mpMovePicked[slot] != null) return _mpMovePicked[slot];
        _mpMoveScale[slot] = scale;
        float want = units * scale;
        int pick = MpMoveSizes[^1];
        foreach (int s in MpMoveSizes) if (s >= want - 0.05f) { pick = s; break; }
        return _mpMovePicked[slot] = CachedPng("move-" + Inv(pick) + ".png") ?? _mpMovePicked[slot];
    }
}
