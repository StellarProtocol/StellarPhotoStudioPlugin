using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// House style (Stellar Design Language, Knowledge Base\Stellar-Design-Language.md), copied from StellarMultiToolPlugin
// Plugin.Style.cs and trimmed to what Experiment uses (first user: the Homestead Copy window). Older Experiment windows
// keep their plain look; new or redesigned ones build from these blocks.
//
// Toolkit limits behind some choices (WindowBuilder-Patterns.md):
//   • Plain TextElement ignores FontSize on Menu windows (fixed 14px) — only the styled path (Bold/Emphasis) honours it,
//     so the small caption is Bold+FontSize while hints/status lines stay at the fixed plain size.
//   • Row/Column Gap 0 means the DEFAULT gap (8/12), never zero — every container here passes an explicit Gap.
//   • Bold can't be toggled live → an on/off chip is two complete pills swapped by a ConditionalElement, each in a
//     fixed-width cell so the swap never moves its neighbours. Same for enabled/disabled pills.
internal sealed partial class MotionStudio
{
    // ── palette: LIVE from the current framework theme ────────────────────────────────────────────────────────────
    // Every surface/text colour is DERIVED from _services.Theme.Colors on each call and handed to elements as a Func, so
    // a theme switch repaints on the next refresh. Only SEMANTIC colours stay fixed (status green, danger red).
    private static readonly ColorRgba PanelShade  = new(0f, 0f, 0f, 0.20f);   // panel = background darkened
    private const float TileTextMix     = 0.10f;   // raised tile = panel + 10% MenuText
    private const float NeutralMix      = 0.22f;   // neutral pill = panel + 22% MenuMuted
    private const float PillMinContrast = 4.5f;    // WCAG AA for the pill labels

    private static readonly ColorRgba StatusOn    = Rgb(0x5fd38d);
    private static readonly ColorRgba ErrorText   = Rgb(0xff8a8b);
    private static readonly ColorRgba DangerFill  = Rgb(0xff4d4f, 0.85f);
    private static readonly ColorRgba White       = new(1f, 1f, 1f);
    private static readonly ColorRgba Transparent = new(0f, 0f, 0f, 0f);

    private IThemeMenuColors Menu => _services.Theme.Colors;

    private ColorRgba TextColor()    => Menu.MenuText;
    private ColorRgba MutedColor()   => Menu.MenuMuted;
    private ColorRgba PanelColor()   => Over(PanelShade, Menu.MenuBackground);
    private ColorRgba TileColor()    => Over(Menu.MenuText with { A = TileTextMix }, PanelColor());
    private ColorRgba NeutralFill()  => Over(Menu.MenuMuted with { A = NeutralMix }, PanelColor());
    private ColorRgba PrimaryFill()  => Menu.MenuAccent;
    // House rule R7: white labels on SOLID fills (Primary, Danger) only need 3:1; 4.5:1 is for tinted fills. At 4.5 a mid
    // accent (pink theme, white ≈ 3.3:1) pushed every Primary label to near-black (user report 2026-12-02).
    private const float SolidMinContrast = 3f;
    private ColorRgba PrimaryText()  => EnsureContrast(White, PrimaryFill(), SolidMinContrast);
    private ColorRgba NeutralText()  => EnsureContrast(TextColor(), NeutralFill(), PillMinContrast);
    private ColorRgba DangerText()   => EnsureContrast(White, Over(DangerFill, PanelColor()), SolidMinContrast);

    // Nudges fg toward white (dark bg) or black (light bg) in 15% steps until it reaches minRatio against the opaque bg
    // (ChatTools Plugin.Tabs.cs). Pure struct math — no allocation on the per-refresh colour funcs.
    private static ColorRgba EnsureContrast(ColorRgba fg, ColorRgba bg, float minRatio)
    {
        float lb = Luminance(bg);
        var target = lb < 0.179f ? new ColorRgba(1f, 1f, 1f) : new ColorRgba(0f, 0f, 0f);
        for (int i = 0; i < 12 && ContrastRatio(Luminance(fg), lb) < minRatio; i++) fg = Mix(fg, target, 0.15f);
        return fg with { A = 1f };
    }

    private static float ContrastRatio(float la, float lb)
        => (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);
    private static float Luminance(ColorRgba c) => 0.2126f * Lin(c.R) + 0.7152f * Lin(c.G) + 0.0722f * Lin(c.B);
    private static float Lin(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    private static ColorRgba Mix(ColorRgba a, ColorRgba b, float t)
        => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, 1f);
    private static ColorRgba Over(ColorRgba fg, ColorRgba bg) => Mix(bg, fg with { A = 1f }, fg.A);
    private static ColorRgba Rgb(uint rgb, float a = 1f) =>
        new(((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f, a);

    private const float ToolIconSize = 40f;

    // ── embedded PNGs ─────────────────────────────────────────────────────────────────────────────────────────────
    // Read once per resource and kept: ImageElement Funcs are polled. A missing resource caches null.
    private static readonly Dictionary<string, byte[]?> _pngCache = new();

    private static byte[]? CachedPng(string file) => CachedRes("Stellar.PhotoStudio.motion." + file);

    // Any embedded resource by its full logical name (Photo Studio's own icons: "Stellar.PhotoStudio.icons.<size>.<name>.png").
    private static byte[]? CachedRes(string name)
    {
        var file = name;
        if (_pngCache.TryGetValue(file, out var png)) return png;
        try
        {
            using var s = typeof(MotionStudio).Assembly.GetManifestResourceStream(name);
            if (s != null) { using var ms = new System.IO.MemoryStream(); s.CopyTo(ms); png = ms.ToArray(); }
        }
        catch { png = null; }
        _pngCache[file] = png;
        return png;
    }

    // ── building blocks ───────────────────────────────────────────────────────────────────────────────────────────
    // Fixed-size square icon: the Cell pins the column, the inner Row keeps the image at its intrinsic size instead of
    // the Cell's force-expanded width (the icon-squish gotcha).
    private static HudElement IconBox(Func<byte[]?> png, float size) => new CellElement(
        new RowElement(new HudElement[] { new ImageElement(png, (int)size, (int)size) }, Justify: RowJustify.Center),
        Width: size);

    // Accent icon tile (house rule: art can't follow the theme → a LIVE accent Bubble with a flat white glyph centred).
    // 40 px tile → 24 px glyph, radius ≈ 22 % of the side. The glyph is Live so a UI-scale change swaps in the matching
    // pre-drawn size (the png Func picks it). Fixed-width Cell = no icon squish.
    private const int ToolGlyphSize = 24;

    private HudElement AccentIconBox(Func<byte[]?> png, float size, int glyph)
    {
        float pad = (size - glyph) / 2f;
        return new CellElement(new BubbleElement(
            new RowElement(new HudElement[] { new ImageElement(png, glyph, glyph) { Live = true } }, Gap: 0.01f,
                Justify: RowJustify.Center))
        {
            FillColorFn = () => Menu.MenuAccent, CornerRadius = MathF.Round(size * 0.22f), PaddingX = pad, PaddingY = pad,
        }, Width: size);
    }

    // Icon + bold title over a live status line.
    private HudElement ToolHeader(Func<byte[]?> icon, string title, HudElement status) =>
        ToolHeader(IconBox(icon, ToolIconSize), title, status);

    private HudElement ToolHeader(HudElement icon, string title, HudElement status) => ToolHeader(icon, () => title, status);

    private HudElement ToolHeader(HudElement icon, Func<string> title, HudElement status) =>
        ToolHeader(icon, new TextElement(title, Color: () => TextColor(), Emphasis: true, NoWrap: true), status);

    // Title line as an element (a title + chip row, MsTitleWithChip).
    private HudElement ToolHeader(HudElement icon, HudElement titleLine, HudElement status) => new RowElement(
        new HudElement[]
        {
            icon,
            new ColumnElement(new HudElement[] { titleLine, status }, Gap: 2f),
        }, Gap: 10f);

    // Header title + an amber CAUTION chip right of it (Add monster "EXPERIMENTAL" 2026-12-02, Motion Studio "BETA" 12-02).
    // Chip: 20 px high (strut, no vertical padding — no taller than the emphasis title line, so the header / status don't
    // move), r9 (side/2 − 1), bold 11, theme-live Caution — label in Caution (contrast-checked) on Caution@0.18 over the
    // window background (the header sits on the window, not on a SectionPanel). It hugs its label (MaxWidth only guards the
    // parent-cap collapse), so every locale fits and CJK stays short.
    private const float MsCautionChipH = 20f;

    private ColorRgba MsCautionChipFill() => Over(MsCaution() with { A = 0.18f }, Menu.MenuBackground);

    private HudElement MsTitleWithChip(Func<string> title, string chipKey) => new RowElement(new HudElement[]
    {
        new TextElement(title, Color: () => TextColor(), Emphasis: true, NoWrap: true),
        new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MsCautionChipH),   // height strut
            new TextElement(() => L(chipKey), Color: () => MsRateAmber(MsCautionChipFill()), NoWrap: true, FontSize: 11)
                { Bold = true, CenterCaps = true },
        }, Gap: 0.01f))
        {
            FillColorFn = () => MsCautionChipFill(), CornerRadius = RoundRadius(MsCautionChipH), PaddingX = 7f, PaddingY = 0f,
            MaxWidth = 140f,
        },
    }, Gap: 6f);

    // ── pill buttons ──────────────────────────────────────────────────────────────────────────────────────────────
    // ONE build for every labelled button: a fill-tinted Bubble around a SelectableElement; a PillStrutHeight spacer on
    // each side of the bold-13 label + the selectable's 4+4 vertical padding = 28 px. `width` > 0 fixes the label box
    // (pills in a Row, equal pairs). See MultiTool Plugin.Style.cs for the full reasoning.
    private const float PillStrutHeight = 20f;
    private const float PillPadX        = 6f;
    private const float PillPairWidth   = 96f;
    // Round = radius side/2 − 1 (house rule 1): with side/2 the sliced fill's 2r+2 minimum makes the control 2 px taller.
    // Bubble CornerRadius 0 = the shared 3 px chip, which reads square on a 28 px pill.
    private const float PillHeight      = 28f;
    private static float RoundRadius(float side) => side / 2f - 1f;
    // SelectableElement's own padding — the disabled pill (no selectable) re-creates it on its bubble so it measures
    // exactly like the enabled one (no jump on enable/disable).
    private const float SelectablePadX  = 6f, SelectablePadY = 4f;

    // A one-line text that takes ALL the width its Row has left and ellipsizes only there (MultiTool FillEllipsized, KB
    // WindowBuilder-Patterns "fill-and-ellipsize"): Width 1 = a 1 px preferred width, so it never competes with its
    // siblings; the weighted Cell takes the leftover and stretches the text to it. A plain Ellipsize text with no Width
    // shrinks with its neighbours and keeps its first cut ("Press Open fol…" beside empty space). Fixed-width windows only.
    private static HudElement MsFill(TextElement t) => new CellElement(t with { Width = 1f, NoWrap = true, Ellipsize = true }, Weight: 1f);

    private static HudElement PillLabelRow(Func<string> label, Func<ColorRgba> text, float width) => new RowElement(
        new HudElement[]
        {
            new SpacerElement(PillPadX, PillStrutHeight),
            new TextElement(label, Color: () => text(), Width: width, Align: TextAlign.Center, NoWrap: true,
                FontSize: 13) { Bold = true, CenterCaps = true, Ellipsize = width > 0f },   // cap-height centring (fw 2.33,
                // house rule 9); a fixed label box cuts a long translation with "…" instead of overflowing the pill
            new SpacerElement(PillPadX, PillStrutHeight),
        }, Gap: 0.01f, Justify: RowJustify.Center);

    private static HudElement PillButton(Func<string> label, Func<ColorRgba> fill, Func<ColorRgba> text, Action onClick,
        float width = 0f) => new BubbleElement(new SelectableElement(PillLabelRow(label, text, width), OnClick: onClick))
        {
            FillColorFn = () => fill(), PaddingX = 0f, PaddingY = 0f, CornerRadius = RoundRadius(PillHeight),
        };

    private HudElement PrimaryButton(Func<string> label, Action onClick, float width = 0f) =>
        PillButton(label, PrimaryFill, PrimaryText, onClick, width);
    private HudElement NeutralButton(Func<string> label, Action onClick, float width = 0f) =>
        PillButton(label, NeutralFill, NeutralText, onClick, width);
    private HudElement DangerButton(Func<string> label, Action onClick, float width = 0f) =>
        PillButton(label, () => DangerFill, DangerText, onClick, width);

    // Dimmed, non-interactive twin of a pill (same geometry: the bubble padding stands in for the selectable's), shown
    // by a ConditionalElement wrapping the WHOLE pill. `behind` = the surface it sits on (panel or tile).
    private HudElement DisabledButton(Func<string> label, Func<ColorRgba> behind, float width = 0f) => new BubbleElement(
        PillLabelRow(label, () => Mix(MutedColor(), behind(), 0.25f), width))
    {
        FillColorFn = () => Over(MutedColor() with { A = 0.14f }, behind()),
        PaddingX = SelectablePadX, PaddingY = SelectablePadY, CornerRadius = RoundRadius(PillHeight),
    };

    // RECESSED twin (house rule 22, the newer look — LoadoutSwitcher Plugin.Style.cs): a sunken fill darker than the
    // surface (black @28 %, translucent so it fades with the window), a faint label raised to 2:1, same geometry as the
    // pill, no click. Used by the Motion Player; older Experiment windows keep DisabledButton.
    private static readonly ColorRgba RecessShade = new(0f, 0f, 0f, 0.28f);

    private ColorRgba RecessedLabel(ColorRgba behind)
    {
        var bg = Over(RecessShade, behind);
        return EnsureContrast(Over(TextColor() with { A = 0.32f }, bg), bg, 2f);
    }

    private HudElement RecessedButton(Func<string> label, Func<ColorRgba> behind, float width = 0f) => new BubbleElement(
        PillLabelRow(label, () => RecessedLabel(behind()), width))
    {
        FillColorFn = () => RecessShade, PaddingX = SelectablePadX, PaddingY = SelectablePadY, CornerRadius = RoundRadius(PillHeight),
    };

    // `pill` while `enabled`, its recessed twin otherwise (whole-pill swap: bold can't toggle live).
    private HudElement PillOrRecessed(Func<bool> enabled, HudElement pill, Func<string> label, Func<ColorRgba> behind,
        float width = 0f) => new ConditionalElement(enabled, pill, RecessedButton(label, behind, width));

    // Primary pill when `enabled`, its disabled twin otherwise.
    private HudElement PrimaryButtonIf(Func<bool> enabled, Func<string> label, Action onClick, Func<ColorRgba> behind,
        float width = 0f) =>
        new ConditionalElement(enabled, PrimaryButton(label, onClick, width), DisabledButton(label, behind, width));

    // Two pills side by side at equal widths (both labels share PillPairWidth so the weighted cells split equally).
    private static HudElement PillPair(HudElement left, HudElement right) => new RowElement(new HudElement[]
    {
        new CellElement(left,  Weight: 1f),
        new CellElement(right, Weight: 1f),
    }, Gap: 8f);

    // A rounded panel (background darkened, live): small UPPERCASE caption + right-aligned muted hint, then children.
    // Directly in the window Column it FILLS the width.
    private HudElement SectionPanel(Func<string>? caption, Func<string>? hint, params HudElement[] children)
    {
        var items = new List<HudElement>(children.Length + 1);
        if (caption != null || hint != null)
            items.Add(new RowElement(new HudElement[]
            {
                new TextElement(() => caption == null ? "" : MsUpper(caption()),
                    Color: () => MutedColor(), NoWrap: true, FontSize: 12) { Bold = true },
                new SpacerElement(0f),   // flexible: pushes the hint to the right edge
                new TextElement(() => hint?.Invoke() ?? "", Color: () => MutedColor(), NoWrap: true),
            }, Gap: 6f));
        items.AddRange(children);
        return new BubbleElement(new ColumnElement(items, Gap: 6f))
        {
            FillColorFn = () => PanelColor(), CornerRadius = 6f, PaddingX = 10f, PaddingY = 8f,
        };
    }

    // UPPERCASE captions without a per-refresh allocation: cached per source string (catalog strings are stable
    // instances, and the set is small — one per caption per language).
    private readonly Dictionary<string, string> _msUpper = new(StringComparer.Ordinal);

    private string MsUpper(string s)
    {
        if (!_msUpper.TryGetValue(s, out var u)) _msUpper[s] = u = s.ToUpperInvariant();
        return u;
    }

    // ── tab chip ──────────────────────────────────────────────────────────────────────────────────────────────────
    // A clickable chip: on = bold accent text on a 25% accent pill (live theme accent), off = muted on a faint muted pill.
    // Two complete pills swapped by a Conditional; each in a fixed-width cell with a height strut so on/off are the same
    // size (bold is taller). Bare selectable = click target with no tint/padding of its own, so geometry is the chip's.
    private const float ChipStrutHeight = 22f;   // + 2×1 padding = 24

    // labelKey = a catalog key, resolved at draw time (a language switch relabels it; the fixed width is sized for the
    // longest locale and the label ellipsizes past it).
    private HudElement TabChip(string labelKey, float width, Func<bool> on, Action onClick) => new ConditionalElement(on,
        ChipPill(new TextElement(() => L(labelKey), Align: TextAlign.Center, NoWrap: true,
                     Color: () => EnsureContrast(Menu.MenuAccent, Over(Menu.MenuAccent with { A = 0.25f }, PanelColor()), 3f))
                 { Bold = true, CenterCaps = true, Ellipsize = true },
                 () => Over(Menu.MenuAccent with { A = 0.25f }, PanelColor()), width, onClick),
        ChipPill(new TextElement(() => L(labelKey), Color: () => MutedColor(), Align: TextAlign.Center, NoWrap: true)
                     { CenterCaps = true, Ellipsize = true },
                 () => MutedColor() with { A = 0.15f }, width, onClick));

    private static HudElement ChipPill(TextElement text, Func<ColorRgba> fill, float width, Action onClick) =>
        new SelectableElement(new CellElement(
            new BubbleElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, ChipStrutHeight),   // width 0 + height > 0 = a non-flexible height strut
                    text,
                }, Gap: 0.01f, Justify: RowJustify.Center))
            { FillColorFn = () => fill(), PaddingX = 4f, PaddingY = 1f, MaxWidth = width, CornerRadius = RoundRadius(ChipStrutHeight + 2f) },
            Width: width), OnClick: onClick) { Bare = true };

    // ── result line ───────────────────────────────────────────────────────────────────────────────────────────────
    // Green/red feedback under the panel that caused it, on a 12% wash of its colour; fades out over its last 0.5 s.
    // FIXED geometry: the line is always present (empty + transparent when idle) and its height is pinned by a strut
    // sized for `lines` text lines, so a message appearing or clearing never moves the content below it.
    private sealed class ResultMsg
    {
        public string Text = "";
        public bool   Ok;
        public float  Until;   // realtime s; 0 = none
    }

    private const float ResultShowSec = 4f, ResultFadeSec = 0.5f, ResultLineHeight = 19f;

    private static float Now => UnityEngine.Time.realtimeSinceStartup;

    private static void Show(ResultMsg m, bool ok, string text, float sec = ResultShowSec)
    { m.Ok = ok; m.Text = text; m.Until = Now + sec; }

    private static float ResultAlpha(ResultMsg m)
    {
        float left = m.Until - Now;
        return left <= 0f ? 0f : MathF.Min(1f, left / ResultFadeSec);
    }

    private HudElement ResultLine(ResultMsg m, int lines) => new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, ResultLineHeight * lines),
            new CellElement(new TextElement(() => ResultAlpha(m) > 0f ? m.Text : "",
                Color: () => (m.Ok ? StatusOn : ErrorText) with { A = ResultAlpha(m) }), Weight: 1f),
        }, Gap: 0.01f))
    {
        FillColorFn = () => (m.Ok ? StatusOn : ErrorText) with { A = 0.12f * ResultAlpha(m) },
        CornerRadius = 4f, PaddingX = 8f, PaddingY = 2f,
    };

    // Remove (✕) icon button colours (Experiment Homestead list).
    private static readonly ColorRgba RemoveWash  = Rgb(0xff4d4f, 0.22f);
    private static readonly ColorRgba RemoveGlyph = Rgb(0xff8a8b);

    // Card fill of the Experiment callout cards (menu background pulled toward black), used by the count-in badge.
    private static readonly ColorRgba CardBlack = new(0f, 0f, 0f, 1f);
    private ColorRgba MechCardFill(float alpha) => Mix(_services.Theme.Colors.MenuBackground, CardBlack, 0.45f) with { A = alpha };

    // "rrggbb" for a rich-text <color=#…> tag.
    private static string Hex(ColorRgba c) =>
        $"{(int)(Math.Clamp(c.R, 0f, 1f) * 255f + 0.5f):x2}{(int)(Math.Clamp(c.G, 0f, 1f) * 255f + 0.5f):x2}{(int)(Math.Clamp(c.B, 0f, 1f) * 255f + 0.5f):x2}";
}
