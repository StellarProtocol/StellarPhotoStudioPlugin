using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Segmented pill control — the house .seg, ported from PhotoStudio Style\Plugin.Style.Segmented.cs (first Experiment
// user: Add monster's Beasts [Stand up | Four legs], .MotionPlayer.MonsterWindow.cs):
//   recessed track (RecessShade, r13, 28 px tall, 2 px inset) holding 24 px option pills (r11), 2 px apart.
//   selected = accent fill + bold label (white, pushed to 4.5:1 on the accent like the Primary pill)
//   others   = bold MUTED label (pushed to ≥ 3:1 on the track), hover = a soft Text@0.08 wash in the pill's shape.
// Every option's label box is FIXED, so changing the selection never moves anything. All labels are bold 12, so each
// option is ONE bubble with colour Funcs — no Conditional swap (bold can't toggle live). Labels are catalog KEYS resolved
// at draw time, so a language switch relabels live (the label boxes are sized for the longest locale).
internal sealed partial class MotionStudio
{
    private const float SegH = 28f, SegTrackInset = 2f, SegGap = 2f, SegPadX = 9f;
    private const float SegOptionH = SegH - 2f * SegTrackInset;   // 24
    private const float SegChipMinContrast = 3f, SegHoverMix = 0.08f;

    // Outer width of one option = label box + 2 × SegPadX; the whole track = Σ options + gaps + 2 × inset.
    private static float SegmentPillWidth(float labelW) => labelW + 2f * SegPadX;

    private sealed class SegHover { public bool On; }

    /// <param name="get">The selected index (out of range = nothing selected).</param>
    /// <param name="set">Called with the clicked index (not for the already-selected option).</param>
    private HudElement Segmented(string[] labelKeys, float[] labelWidths, Func<int> get, Action<int> set)
    {
        if (labelWidths.Length != labelKeys.Length) throw new ArgumentException("one label width per option", nameof(labelWidths));
        var options = new HudElement[labelKeys.Length];
        for (int i = 0; i < options.Length; i++) options[i] = SegmentOption(labelKeys[i], labelWidths[i], i, get, set);
        return new BubbleElement(new RowElement(options, Gap: SegGap))
        {
            FillColorFn = () => RecessShade,   // sunken, translucent: fades with the window by itself
            CornerRadius = RoundRadius(SegH), PaddingX = SegTrackInset, PaddingY = SegTrackInset,
        };
    }

    private HudElement SegmentOption(string labelKey, float labelW, int index, Func<int> get, Action<int> set)
    {
        var hover = new SegHover();
        bool Selected() => get() == index;
        ColorRgba Track() => Over(RecessShade, PanelColor());
        ColorRgba Label() => Selected() ? PrimaryText() : EnsureContrast(MutedColor(), Track(), SegChipMinContrast);
        ColorRgba Fill() => Selected() ? PrimaryFill()
                          : hover.On ? TextColor() with { A = SegHoverMix }
                          : Transparent;
        return new BubbleElement(new SelectableElement(
            new RowElement(new HudElement[]
            {
                new SpacerElement(SegPadX, SegOptionH),
                new TextElement(() => L(labelKey), Color: () => Label(), Width: labelW, Align: TextAlign.Center,
                    NoWrap: true, FontSize: 12) { Bold = true, CenterCaps = true, Ellipsize = true },
                new SpacerElement(SegPadX, SegOptionH),
            }, Gap: 0.01f, Justify: RowJustify.Center),
            OnClick: () => { if (!Selected()) set(index); })
            { Bare = true, OnHover = over => hover.On = over })
        {
            FillColorFn = () => Fill(),
            CornerRadius = RoundRadius(SegOptionH), PaddingX = 0f, PaddingY = 0f, MaxWidth = SegmentPillWidth(labelW),
        };
    }
}
