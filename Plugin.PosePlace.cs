using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// Pose › PLACE (approved prototype _scratch\prototypes\ps-place-person.html, 2026-12-02; replaces ROTATE) on fw 2.38
// IPosePlacement:
//   caption  PLACE · muted hint "from where they stood" (You before a copy exists: "moving makes a copy of you")
//   rows     [X side] [Z forward] [Y height] ±50 m (axis letters in the gizmo colours X red / Z blue / Y green, like Motion
//            Studio's Place popover) and [Turn] (the old Rotate slider, ±180°), each a signed bold readout "+0.80 m" / "+40°"
//   row      Move in world chip (the in-world gizmo, Plugin.PosePlaceGizmo.cs) · flexible · [Sync position] · Reset place · ?
//            (Sync position: another player's ready copy only — Plugin.PoseSync.cs, prototype ps-sync-position.html)
// Below, a caption-less panel holds Reset this person | Remove copy (Plugin.Section.Pose.cs).
// Values: the framework's own placement (IPoseTarget.Placement, through PosingController) and the panel's Yaw — no second
// copy to drift. While the gizmo drags they are re-read on a 5 Hz step (and the window marked dirty on that step only);
// a slider / button shows its value at once. Readout strings are rebuilt only when the rounded value (cm / whole degrees)
// or the language changes. Sliders write cm-rounded values, and PosingController.SetPlacement writes only on a change.
public sealed partial class Plugin
{
    private const int PzSide = 0, PzFwd = 1, PzUp = 2, PzTurn = 3;
    private const float PlaceMaxM = 50f;          // fw IPosePlacement clamp (= Motion Studio's copies, PlaceMath)
    private const float PlaceLiveHz = 5f;         // readouts while the gizmo drags
    // Prototype .k / .v: label column 78 (letter 11 + 3 + the word: th "หน้า-หลัง" is the widest word), value 58
    // ("-50.00 m" / th "-50.00 ม." bold 12).
    private const float PlaceLabelW = 78f, PlaceValueW = 58f, PlaceLetterW = 11f;
    // Move in world chip, bold 12 ≈ 6.8 px / Latin char: fil "Ilipat sa mundo" ≈ 102. Reset place label box, bold 13 ≈ 7.5 px:
    // fil "I-reset ang puwesto" ≈ 130.
    private static readonly ChipStyle WorldChip = new("pz.place.world", "pz.place.world", 106f, ChipTone.Accent);
    private const float PlaceResetLabelW = 136f;

    private readonly float[] _pzSh = new float[4];
    private int _pzShStep = -1, _pzShFrame = -1;
    private readonly string[] _pzTxt = { "", "", "", "" };
    private readonly long[] _pzTxtKey = { long.MinValue, long.MinValue, long.MinValue, long.MinValue };
    private readonly string?[] _pzTxtFmt = new string?[4];

    private HudElement PlacePanel() => LivePanel(UpperLoc("pz.place"), PlaceHint, null, new HudElement[]
    {
        PlaceRow(PzSide, "X", PlaceGizmo.AxisX, "ms.place.side", PlaceMaxM),
        PlaceRow(PzFwd, "Z", PlaceGizmo.AxisZ, "ms.place.forward", PlaceMaxM),
        PlaceRow(PzUp, "Y", PlaceGizmo.AxisY, "ms.place.height", PlaceMaxM),
        PlaceRow(PzTurn, null, default, "ms.place.turn", PosingController.MaxYaw),
        // A copy of you over the photo-member limit leaves your target Ready, so the Person panel's Full note can't say it.
        new ConditionalElement(() => _posingCtl.PlaceFull && !_posingCtl.Full, NoteLine(Loc("pz.full"))),
        new RowElement(new HudElement[]
        {
            Chip(() => _pzWorld, SetMoveInWorld, WorldChip, () => _posingCtl.Available),
            new CellElement(new SpacerElement(0f, 1f), Weight: 1f),
            PlaceSyncPill(),   // Plugin.PoseSync.cs — another player's ready copy only; absent (no gap) otherwise
            Pill(PillKind.Neutral, "pz.place.reset", ResetPlace, PlaceResetLabelW, enabled: CanResetPlace),
            HelpButton(new HelpKeys("pz.place", "pz.help.place", SecPose)),
        }, Gap: RowGap),
        PlaceSyncNote(),   // "<Name> is out of range. Can't sync." — only while it applies
    });

    // You posed live: the first move makes a copy of you (fw), so the hint says so; everyone else is measured from the spot
    // they stood on.
    private string PlaceHint() =>
        T(_posingCtl.SubjectIsSelf && !_posingCtl.HasCopy ? "pz.place.hintYou" : "pz.place.hint");

    /// <summary>[letter + word] · slider (flexes) · signed readout — prototype .line.</summary>
    private HudElement PlaceRow(int axis, string? letter, ColorRgba letterColor, string wordKey, float range)
    {
        var word = new TextElement(Loc(wordKey), Color: () => RowLabelColor(PoseEnabled), NoWrap: true, FontSize: 12)
            { Bold = true, Ellipsize = true };
        var letterInk = new ContrastCache();
        HudElement label = letter == null
            ? new RowElement(new HudElement[] { new SpacerElement(0f, PillH), word }, Gap: 0.01f)
            : new RowElement(new HudElement[]
            {
                new SpacerElement(0f, PillH),
                new TextElement(() => letter, Color: () => letterInk.Get(letterColor, PanelColor(), 3f), Width: PlaceLetterW,
                    NoWrap: true, FontSize: 12) { Bold = true },
                word,
            }, Gap: 3f);
        return new RowElement(new HudElement[]
        {
            new CellElement(label, Width: PlaceLabelW),
            new CellElement(KitSlider(() => PlaceShown(axis), v => PlaceSet(axis, v), -range, range, PoseEnabled), Weight: 1f),
            new CellElement(new TextElement(() => PlaceReadout(axis), Color: () => RowLabelColor(PoseEnabled), Width: PlaceValueW,
                Align: TextAlign.Right, NoWrap: true, FontSize: 12) { Bold = true }, Width: PlaceValueW),
        }, Gap: RowGap);
    }

    /// <summary>A rounded section panel with no caption row (the Reset this person | Remove copy panel).</summary>
    private HudElement PlainPanel(HudElement[] children) => new BubbleElement(new ColumnElement(children, Gap: 6f))
    {
        FillColorFn = () => Fade(PanelColor()), CornerRadius = TileRadius, PaddingX = 10f, PaddingY = 8f,
    };

    // ── values ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Once per rendered refresh (8 getters share it); while the gizmo drags, only on the 5 Hz step.
    private void PlaceSync()
    {
        int frame = UnityEngine.Time.frameCount;
        if (frame == _pzShFrame) return;
        _pzShFrame = frame;
        if (_pzGz is { Dragging: true })
        {
            int step = (int)(UnityEngine.Time.unscaledTime * PlaceLiveHz);
            if (step == _pzShStep) return;
            _pzShStep = step;
        }
        var pl = _posingCtl.Placement;
        _pzSh[PzSide] = pl.Side; _pzSh[PzFwd] = pl.Forward; _pzSh[PzUp] = pl.Height;
        _pzSh[PzTurn] = _posingCtl.State.Yaw;
    }

    private void PlaceShowNow() { _pzShFrame = -1; _pzShStep = -1; }

    private float PlaceShown(int axis)
    {
        PlaceSync();
        return _pzSh[axis];
    }

    // "+0.80 m" / "-0.60 m" / "0.00 m" / "+40°" (ASCII minus: U+2212 isn't trusted in the game font); "…" while the copy loads.
    private string PlaceReadout(int axis)
    {
        if (_posingCtl.Loading) return "…";
        PlaceSync();
        double v = _pzSh[axis];
        long k = axis == PzTurn ? (long)Math.Round(v) : (long)Math.Round(v * 100.0);
        string fmtKey = axis == PzTurn ? "ms.place.deg" : "ms.place.m";
        string fmt = T(fmtKey);
        if (k == _pzTxtKey[axis] && ReferenceEquals(fmt, _pzTxtFmt[axis])) return _pzTxt[axis];
        _pzTxtKey[axis] = k;
        _pzTxtFmt[axis] = fmt;
        string sign = k > 0 ? "+" : k < 0 ? "-" : "";
        string num = axis == PzTurn
            ? sign + Math.Abs(k).ToString(CultureInfo.InvariantCulture)
            : sign + (Math.Abs(k) / 100.0).ToString("0.00", CultureInfo.InvariantCulture);
        return _pzTxt[axis] = _loc.TFormat(fmtKey, num);
    }

    // ── edits ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // A slider frame: Turn = the old Rotate (continuous, clamped ±180 by the controller); the three axes in whole cm.
    private void PlaceSet(int axis, float v)
    {
        if (axis == PzTurn) _posingCtl.SetYaw(v);
        else
        {
            v = MathF.Round(v * 100f) / 100f;
            var p = _posingCtl.Placement;
            _posingCtl.SetPlacement(axis == PzSide ? v : p.Side, axis == PzFwd ? v : p.Forward, axis == PzUp ? v : p.Height);
            MmdFollowCopyOfYou();   // Plugin.MmdPose.cs — the first move on you made a copy of you: your pose file goes with it
        }
        PlaceShowNow();
    }

    // Back on the anchor, facing as they stood (Turn 0); a copy / the copy of you stays there (Reset this person is the pose too, Remove copy the copy).
    private void ResetPlace()
    {
        _posingCtl.SetPlacement(0f, 0f, 0f);
        if (_posingCtl.State.Yaw != 0f) _posingCtl.SetYaw(0f);
        PlaceShowNow();
        _panelWin.MarkDirty();
    }

    private bool CanResetPlace() => PoseEnabled() && (!_posingCtl.Placement.IsZero || _posingCtl.State.Yaw != 0f);

    private void SetMoveInWorld(bool on)
    {
        _pzWorld = on;
        PlaceGizmoSync();   // Plugin.PosePlaceGizmo.cs
        _panelWin.MarkDirty();
    }
}
