using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio help — the round "?" (ARM ANGLE row, Camera tune rows) and the shared help popover (house recipe,
// Stellar-Design-Language.md §"Round '?' help" / "Help popover"; port of Maestro Plugin.Help.cs + Plugin.Help.Tip.cs):
//   "?"      Bubble{Neutral / hover Text@0.10 / open Accent@0.35, r11} → Selectable{Bare, OnClickWithRect} →
//            Row[24 px strut, bold-12 "?" CenterGlyphs] = exactly 24×24.
//   popover  non-persisted GlassMenu window, no title bar (the whole frame drags), 360 wide: [32 px accent tile with a
//            white bold "?"] [bold "Tilt arms down" / muted "ARM ANGLE · HELP"] … [round icon-only ✕], then the text in
//            one Tile-coloured box. Anchored under the "?" (OnClickWithRect is SCREEN px, SetRect takes CANVAS units →
//            scaled), right-aligned to it, clamped to the canvas; re-click closes.
// The first-ever open mounts the window and applies its DefaultRect AFTER our SetRect (WindowBuilder-Patterns.md,
// click-to-open tooltip) → the anchored rect is re-applied on the next few frames via a short Update subscription that
// ends itself (no standing per-frame work).
// ONE popover shared by several "?" (help ids: 0 = ARM ANGLE here, 1..3 = the Camera tune rows, 4 = Add monster Beasts,
// MotionStudio.CameraTuneWindow.cs): the open "?" id + its title / subtitle / body are fields the content reads.
// Re-click on the same "?" closes; a click on another "?" swaps the content and re-anchors in place.
internal sealed partial class MotionStudio
{
    private const float MpfTipW = 360f, MpfTipIcon = 32f;
    private const int   MpfHelpIds = 6;   // 0 ARM ANGLE · 1..3 Camera tune · 4 Add monster Beasts · 5 Camera tune Side
    private const string MpfTipTitle = "Tilt arms down", MpfTipSub = "ARM ANGLE · HELP";
    private const string MpfTipBody = "If a motion's arms sink into the body or hang too low, it was made for a T-pose model. " +
                                      "Turn it on for that motion.";

    private IWindowControl? _mpfTip;
    private WindowRect _mpfTipRect;
    private int _mpfTipTicks;                 // frames left to re-assert the rect (counted once the window shows)
    private int _mpfTipBudget;                // frames left to wait for the first mount
    private bool _mpfTipSub, _mpfTipCloseHover;
    private readonly bool[] _mpfHelpHover = new bool[MpfHelpIds];
    private int _mpfTipId = -1;               // the "?" whose help is shown (-1 = none)
    private string _mpfTipTitle = "", _mpfTipSubText = "", _mpfTipBody = "";

    private void InitMpfTip()
    {
        IWindowControl w = null!;
        w = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          "photostudio.motionstudio.motionfixes.tip",
                Title:       "Help",
                DefaultRect: new WindowRect(MathF.Min(2100f, 2540f - MpfTipW), 20f, MpfTipW, 0f),
                Category:    WindowCategory.Tools,
                Style:       WindowPanelStyle.GlassMenu)
            { Draggable = true, Closable = true, StartVisible = false, ShowTitleBar = false, ShouldRender = MpInWorld },
            Root: BuildMpfTipRoot(),
            OnClose: MpfCloseTip));
        _windows.Add(w);
        _mpfTip = w;
    }

    private bool MpfTipOpen => _mpfTip?.IsShown == true;

    private void MpfToggleTip(int id, string title, string sub, string body, WindowRect r)
    {
        if (_mpfTip == null) return;
        bool open = MpfTipOpen;
        if (open && _mpfTipId == id) { MpfCloseTip(); return; }
        _mpfTipId = id; _mpfTipTitle = title; _mpfTipSubText = sub; _mpfTipBody = body;
        var fw = _services.Framework;
        float k = fw.ScreenWidth > 0 && fw.CanvasWidth > 1f ? fw.CanvasWidth / fw.ScreenWidth : 1f;   // screen px → canvas
        r = new WindowRect(r.X * k, r.Y * k, r.Width * k, r.Height * k);
        float cw = fw.CanvasWidth > 1f ? fw.CanvasWidth : fw.ScreenWidth;
        float ch = fw.CanvasHeight > 1f ? fw.CanvasHeight : fw.ScreenHeight;
        float x = Math.Clamp(r.X + r.Width - MpfTipW, 10f, MathF.Max(10f, cw - MpfTipW - 10f));
        float y = MathF.Min(r.Y + r.Height + 4f, ch - 40f);
        _mpfTipRect = new WindowRect(x, y, MpfTipW, 0f);
        _mpfTip.SetVisible(true);
        _mpfTip.SetRect(_mpfTipRect);   // opens from hidden → lands on top by itself (Rule 5: no BringToFront)
        // Switching from another "?" while open: no remount, and the click on its window activated that window above the
        // popover (fw ≥ 2.30 non-sticky stacking) → front it again (house recipe: "BringToFront when switching tips").
        if (open) _mpfTip.BringToFront();
        _mpfTipTicks = 4;
        _mpfTipBudget = 30;
        if (!_mpfTipSub) { _services.Framework.Update += MpfTipTick; _mpfTipSub = true; }
    }

    private void MpfTipTick(float _)
    {
        if (_mpfTip == null || --_mpfTipBudget < 0 || _mpfTipTicks <= 0) { MpfTipUnsub(); return; }
        if (!_mpfTip.IsShown) return;   // not mounted yet (first open) — wait within the budget
        _mpfTip.SetRect(_mpfTipRect);
        _mpfTipTicks--;
    }

    private void MpfTipUnsub()
    {
        if (_mpfTipSub) { try { _services.Framework.Update -= MpfTipTick; } catch { } }
        _mpfTipSub = false;
    }

    private void MpfCloseTip()
    {
        MpfTipUnsub();
        _mpfTip?.SetVisible(false);
        _mpfTipId = -1;
    }

    // A child window closing: close the popover only when it shows one of that window's "?" (ids lo..hi).
    private void MpfCloseTipOf(int lo, int hi)
    {
        if (_mpfTipId >= lo && _mpfTipId <= hi) MpfCloseTip();
    }

    private bool MpfTipOpenFor(int id) => _mpfTipId == id && MpfTipOpen;

    // ── the round "?" (last child of its row so it sits at the right edge) ────────────────────────────────────────
    private HudElement MpfHelpButton() => MpfHelpButton(0, MpfTipTitle, MpfTipSub, MpfTipBody);

    private HudElement MpfHelpButton(int id, string title, string sub, string body) => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, MpfHelpSize),   // height strut = the side; the label box sets the width
            new TextElement(() => "?", Color: () => NeutralText(), Width: MpfHelpSize, Align: TextAlign.Center,
                NoWrap: true, FontSize: 12) { Bold = true, CenterGlyphs = true },
        }, Gap: 0.01f, Justify: RowJustify.Center),
        OnClick: () => { })   // the work is in OnClickWithRect (needs the button's rect)
    {
        Bare = true,
        OnHover = over => _mpfHelpHover[id] = over,
        OnClickWithRect = r => MpfToggleTip(id, title, sub, body, r),
    })
    {
        FillColorFn = () => MpfTipOpenFor(id) ? Over(Menu.MenuAccent with { A = 0.35f }, NeutralFill())
                          : _mpfHelpHover[id] ? Over(TextColor() with { A = 0.10f }, NeutralFill())
                          : NeutralFill(),
        CornerRadius = RoundRadius(MpfHelpSize), PaddingX = 0f, PaddingY = 0f,
    };

    // ── popover content ───────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildMpfTipRoot() => new ColumnElement(new HudElement[]
    {
        new RowElement(new HudElement[]
        {
            new CellElement(new BubbleElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, MpfTipIcon),
                    new TextElement(() => "?", Color: () => White, Width: MpfTipIcon, Align: TextAlign.Center, NoWrap: true,
                        FontSize: 18) { Bold = true, CenterGlyphs = true },
                }, Gap: 0.01f, Justify: RowJustify.Center))
            {
                FillColorFn = () => Menu.MenuAccent, CornerRadius = MathF.Round(MpfTipIcon * 0.22f), PaddingX = 0f, PaddingY = 0f,
            }, Width: MpfTipIcon),
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(() => _mpfTipTitle, Color: () => TextColor(), NoWrap: true, FontSize: 14) { Bold = true, Ellipsize = true },
                new TextElement(() => _mpfTipSubText, Color: () => MutedColor(), NoWrap: true, FontSize: 11) { Bold = true, Ellipsize = true },
            }, Gap: 1f), Weight: 1f),
            new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, 24f),
                    new TextElement(() => "✕", Color: () => _mpfTipCloseHover ? TextColor() : MutedColor(), Width: 24f,
                        Align: TextAlign.Center, NoWrap: true),
                }, Gap: 0.01f, Justify: RowJustify.Center),
                OnClick: MpfCloseTip) { Bare = true, OnHover = over => _mpfTipCloseHover = over })
            {
                FillColorFn = () => _mpfTipCloseHover ? Menu.MenuText with { A = 0.10f } : Transparent,
                CornerRadius = RoundRadius(24f), PaddingX = 0f, PaddingY = 0f,
            },
        }, Gap: 10f),
        new BubbleElement(new TextElement(() => _mpfTipBody, Color: () => TextColor()))
        {
            FillColorFn = () => TileColor(), CornerRadius = 6f, PaddingX = 10f, PaddingY = 8f,
        },
    }, Gap: 10f);
}
