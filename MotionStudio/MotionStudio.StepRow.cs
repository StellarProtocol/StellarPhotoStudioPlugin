using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the fine-tune row used by MUSIC Offset and every CAMERA row (prototype §1: Offset / Height / Distance /
// Side / Zoom): [label 64] [slider with a centre tick = 0] [‹ 24] [typed box 70] [› 24].
//   slider  0..1 internally (SliderElement Min/Max are fixed at build) through a per-row mapping, so the centre is the
//           neutral value: offsets ±10 s and the camera metres are linear around 0; Zoom is two linear halves (25–100 % on
//           the left, 100–300 % on the right), so 100 % sits on the tick. The tick is a 1 px decorative overlay
//           (LayerStackElement + StackLayer.Rect, fw ≥ 2.34; click-through) — SliderElement has no tick of its own.
//   ‹ ›     one step (0.01 s / 0.05 m / 1 %), clamped to the TYPED range.
//   box     the exact value; type + Enter (or click away) applies — the typed range may exceed the slider (offsets up to
//           ±600 s, zoom 10–500 %). Same edit/echo rules as the exact-frame box (MotionStudio.FrameRow.cs): while typing,
//           Get returns the typed text; a submit with nothing typed is ignored.
// Disabled (no camera file / no music): slider + steps recessed, the box locked, the label muted.
// The SliderElement setter fires every drag frame; the setters only store + mark a debounced song.json write
// (MotionStudio.SongStore.cs), never a synchronous save (Plugin-Performance-Rules.md §5).
// ⚠️ Toolkit: the InputElement box is a fixed 28 px (the prototype's is 24) and the slider draws its accent fill from the
// left edge (the prototype's centred rows have no fill) — neither is configurable in SDK 2.37.
internal sealed partial class MotionStudio
{
    private const float MsStepLabelW = 64f, MsStepBtnW = 24f, MsStepBoxW = 70f, MsStepGap = 6f;
    private const float MsStepSliderW = MsRightInner - MsStepLabelW - 2f * MsStepBtnW - MsStepBoxW - 4f * MsStepGap;   // 170
    private const float MsTickH = 10f, MsKnobW = 14f;

    // The tick is a LayerStack OVERLAY, which always draws above its base (the slider) — so near the centre it drew over
    // the knob. It can't go under instead: the slider can't be the overlay (a non-blocking layer turns raycasts off and
    // the ticker treats its cells as covered → no drag), and StackLayer has no "below" option (fw 2.37). So the tick
    // hides while the knob covers it. Travel is taken as track − knob (the knob centre's shortest possible run), which
    // under-states the distance → it hides a hair early, never late. Pure float math, polled per refresh, no allocation.
    private static bool MsTickClear(float u) =>
        MathF.Abs(u - 0.5f) * (MsStepSliderW - MsKnobW) > MsKnobW / 2f + 1f;

    private sealed class MsStep
    {
        public bool Editing;
        public string Edit = "", Shown = "";
        public bool LessHover, MoreHover;
    }

    /// <summary>One fine-tune row. `toU` / `fromU` map the value to / from the slider's 0..1; `text` formats the value
    /// (a cached string); `clamp` = the typed range.</summary>
    private HudElement MsStepRow(string labelKey, Func<double> get, Action<double> set, Func<double, float> toU,
        Func<float, double> fromU, double step, double min, double max, Func<string> text, Func<bool> enabled)
    {
        var st = new MsStep();
        void Nudge(int dir) { if (enabled()) set(Math.Clamp(Math.Round((get() + dir * step) / step) * step, min, max)); }
        string BoxGet()
        {
            if (st.Editing && enabled()) return st.Edit;
            st.Editing = false;
            return st.Shown = text();
        }
        void BoxChange(string? s)
        {
            s ??= "";
            if (!enabled() || (!st.Editing && s == st.Shown)) return;   // locked, or the echo of our own seed
            st.Editing = true; st.Edit = s;
        }
        void BoxSubmit(string? s)
        {
            if (!st.Editing) return;
            st.Editing = false;
            if (Plugin.ParseNumber(s ?? st.Edit) is { } v) set(Math.Clamp(v, min, max));
        }
        return new RowElement(new HudElement[]
        {
            new CellElement(new TextElement(() => L(labelKey), Color: () => MutedColor(), NoWrap: true) { Ellipsize = true },
                Width: MsStepLabelW),
            new CellElement(new LayerStackElement(
                new SliderElement(() => toU(get()), u => set(fromU(Math.Clamp(u, 0f, 1f))), 0f, 1f, enabled)
                    { SquareHandle = true, HandleSize = MsKnobW, Width = MsStepSliderW },
                new StackLayer(new SpacerElement(1f, MsTickH))
                {
                    Visible = () => MsTickClear(toU(get())),
                    Rect = new LayerRect { Left = MathF.Round(MsStepSliderW / 2f) - 0.5f, Width = 1f, Top = (PillHeight - MsTickH) / 2f, Height = MsTickH },
                    Background = () => Mix(MutedColor(), PanelColor(), 0.35f),
                }), Width: MsStepSliderW),
            MsStepBtn("‹", () => st.LessHover, h => st.LessHover = h, () => Nudge(-1), enabled),
            new CellElement(new InputElement(BoxGet, BoxSubmit, MsStepBoxW, BoxChange)
                { SingleLine = true, Locked = () => !enabled() }, Width: MsStepBoxW),
            MsStepBtn("›", () => st.MoreHover, h => st.MoreHover = h, () => Nudge(+1), enabled),
        }, Gap: MsStepGap);
    }

    // Small round step button (24×24, r11): Neutral on the panel, hover lighter; recessed twin while disabled.
    private HudElement MsStepBtn(string glyph, Func<bool> hovered, Action<bool> onHover, Action click, Func<bool> enabled) =>
        new CellElement(new ConditionalElement(enabled,
            new BubbleElement(new SelectableElement(MsStepGlyph(glyph, () => NeutralText()), OnClick: click)
                { Bare = true, OnHover = onHover })
            {
                FillColorFn = () => hovered() ? Over(TextColor() with { A = 0.08f }, NeutralFill()) : NeutralFill(),
                CornerRadius = RoundRadius(MsStepBtnW), PaddingX = 0f, PaddingY = 0f, MaxWidth = MsStepBtnW,
            },
            new BubbleElement(MsStepGlyph(glyph, () => RecessedLabel(PanelColor())))
            {
                FillColorFn = () => RecessShade, CornerRadius = RoundRadius(MsStepBtnW), PaddingX = 0f, PaddingY = 0f,
                MaxWidth = MsStepBtnW,
            }), Width: MsStepBtnW);

    private static HudElement MsStepGlyph(string glyph, Func<ColorRgba> color) => new RowElement(new HudElement[]
    {
        new SpacerElement(0f, MsStepBtnW),
        new TextElement(() => glyph, Color: () => color(), Width: MsStepBtnW, Align: TextAlign.Center, NoWrap: true),   // plain 14 px "‹" "›"
    }, Gap: 0.01f, Justify: RowJustify.Center);

    // ── mappings + value texts ────────────────────────────────────────────────────────────────────────────────────
    private static Func<double, float> MsLinU(double half) => v => (float)Math.Clamp((v / half + 1.0) * 0.5, 0.0, 1.0);
    private static Func<float, double> MsLinV(double half) => u => (u * 2.0 - 1.0) * half;

    // Zoom (factor): 0.25..1 on the left half, 1..3 on the right half.
    private static float MsZoomU(double z) => (float)(z <= 1.0
        ? Math.Clamp((z - MsCamZoomSliderMin) / (1.0 - MsCamZoomSliderMin), 0.0, 1.0) * 0.5
        : 0.5 + Math.Clamp((z - 1.0) / (MsCamZoomSliderMax - 1.0), 0.0, 1.0) * 0.5);
    private static double MsZoomV(float u) => u <= 0.5f
        ? MsCamZoomSliderMin + u / 0.5 * (1.0 - MsCamZoomSliderMin)
        : 1.0 + (u - 0.5) / 0.5 * (MsCamZoomSliderMax - 1.0);

    // "+0.10 s" / "-1.20 m" / "90 %" — rebuilt only when the shown hundredth changes (ASCII sign, like the old labels).
    private static string MsSigned(MpText t, double v, string unit)
    {
        int k = (int)Math.Round(v * 100);
        if (t.Key != k)
        {
            t.Key = k;
            t.Text = (k > 0 ? "+" : k < 0 ? "-" : "") + (Math.Abs(k) / 100.0).ToString("0.00", CultureInfo.InvariantCulture) + unit;
        }
        return t.Text;
    }
}
