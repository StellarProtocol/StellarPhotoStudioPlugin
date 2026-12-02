using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// MMD camera — the CAMERA BASE and its Place mode (approved prototype _scratch/prototypes/ms-place-camera.html, 2026-12-02).
// The base point is the spot the whole camera move is measured from: the stage anchor (where the first on-stage dancer —
// usually you — stands at Play all, facing its way; MotionStudio.Camera.cs) ⊕ four offsets in the anchor's frame
// (PlaceMath, sideSign = CamSideSign):
//   X side     ±5 m   = the CAMERA panel's Side   (ONE value: _mpCamPl.Side is the store both UIs read and write)
//   Y height   ±5 m   = the CAMERA panel's Height (_mpCamPl.Up)
//   Z forward  ±10 m  NEW, along the anchor's forward (the way the dancers face = toward the camera's side of the stage)
//   Turn       ±180°  NEW, added to the anchor yaw; supersedes the Experiment's debug `mpcam yaw` (that probe isn't ported
//                     to Photo Studio — any future one routes to this Turn)
// Axis / pivot decision: Side and Forward move along the UNTURNED anchor axes (exactly like a copy), so the gizmo's X / Z
// arrows — drawn on those axes — move exactly what their sliders move. Turn then spins the whole camera path about the BASE
// (path = base + yaw(anchorYaw + turn)·local, PlaceMath.TurnedPath), not about the world origin or the anchor. Side's sign
// is the panel's since 12-01: + = the stage right seen from the camera = anchor-local −X; the red arrow is drawn on that
// flipped axis, so it points the way + Side moves. Distance (camera view axis) and Zoom stay per-frame tune terms.
// Saved per song with the other camera values (song.json "camera": "forward", "turn"), loaded on song select. Cold: the
// base point + stage rotation are recomputed only when a value or the anchor changes (MpCamBaseRefresh); MpCamWorld reads
// two cached fields per frame, 0 B.
// Place mode: the CAMERA row's four-arrow button (.CameraPanel.cs). The camera does not need to be on or playing; while no
// group is on stage the anchor is refreshed at entry from where you stand now (what Play all would capture), without
// touching the "captured for this group" flag or the rig-scale read. One Place target at a time (.Place.cs).
internal sealed partial class MotionStudio
{
    internal const double MsCamFwdMax = 10.0;
    private const float MsCamMoveW = MsIconW + MsCardRowGap;   // 34: the row's move button + its gap (the combo gives it up)

    private readonly MpPlace _mpCamPl = new()
    {
        SideSign = PlaceMath.CamSideSign, SideMax = MsCamSideMax, FwdMax = MsCamFwdMax, UpMax = MsCamHeightMax,
    };
    private V3 _mpCamBasePos;          // anchor ⊕ side / forward / height (world); the camera path's pivot
    private bool _mpCamMoveHover, _mpCamMoveHoverPrev;

    // ── base point (cold) ─────────────────────────────────────────────────────────────────────────────────────────
    private void MpCamSetAnchor(V3 pos, double yaw)
    {
        _mpCamPl.HasAnchor = true;
        _mpCamPl.Anchor = pos;
        _mpCamPl.AnchorYaw = yaw;
        MpCamBaseRefresh();
    }

    // Stage rotation = anchor yaw + Turn; base = anchor ⊕ offsets. Read per frame by MpCamWorld.
    private void MpCamBaseRefresh()
    {
        var p = _mpCamPl;
        _mpCamAnchorRot = Facing.Yaw(p.AnchorYaw + p.Turn);
        _mpCamBasePos = p.Pivot;
    }

    // Any of the four changed (popover, gizmo, CAMERA panel row, Reset): live from the next camera frame, song.json saved
    // (debounced — a gizmo drag only moves the due time). The popover refresh is the caller's: at once for a slider / chip /
    // panel row (_plShDirty), on the 5 Hz step for a gizmo drag (MpPlaceGizmoChanged).
    private void MpCamBaseChanged()
    {
        MpCamBaseRefresh();
        MsSongCameraChanged();
    }

    // Not playing: the anchor Play all would capture (MpStageSpot falls back to your model). Cold reflection, at entry only.
    private void MpCamPreviewAnchor()
    {
        try
        {
            if (MpStageSpot(out var pos, out var rot, out _, out _)) MpCamSetAnchor(new V3(pos.x, pos.y, pos.z), MpYawDeg(rot));
        }
        catch (Exception ex) { MpStageLog($"place: camera anchor read failed {ApMsg(ex)}"); }
    }

    // ── Place mode for the camera base ────────────────────────────────────────────────────────────────────────────
    private void MpPlaceCamToggle(WindowRect at)
    {
        if (_mpCamFiles.Count == 0) return;
        if (_plCamBase) { MpPlaceExit("camera move button again"); return; }
        if (!MpGroupActive || !_mpCamHaveAnchor) MpCamPreviewAnchor();
        if (!_mpCamPl.HasAnchor) { MpFail("ms.err.move", L("ms.place.camTitle")); return; }
        if (MpPlaceOn) MpPlGzEndDrag();
        if (_plD != null) { _plD = null; MpPlaceHidePopover(); }   // one target at a time: the copy's popover closes
        _plCamBase = true;
        _plShDirty = true;
        MpPlaceOpenPopover(at, switching: false, cam: true);
        MpPlaceFrameOn();
        var p = _mpCamPl;
        MpStageLog($"place: camera base (anchor {MpPlF(p.Anchor)} yaw {p.AnchorYaw.ToString("0.#", CultureInfo.InvariantCulture)}" +
                   $"{(MpGroupActive && _mpCamHaveAnchor ? ", Play all" : ", your spot now")})");
        MpStatusDirty();
    }

    // A copy's move icon while the camera base is placed: the camera popover closes, the gizmo stays up for the copy.
    private void MpPlaceLeaveCamBase()
    {
        _plCamBase = false;
        MpPlaceHidePopover();
    }

    // Lit (accent wash) = in Place mode, or the base stands off its spot (any of the four non-zero).
    private bool MpCamBaseLit => _plCamBase || _mpCamPl.Off;

    // ── CAMERA row button (house round icon button, like a copy card's; on the PANEL, not a tile) ─────────────────
    private HudElement MsCamMoveButton() => new ConditionalElement(() => _mpCamFiles.Count > 0,
        new BubbleElement(new SelectableElement(MsCamMoveGlyph(null), OnClick: () => { })
        {
            Bare = true,
            OnHover = over => _mpCamMoveHover = over,
            OnClickWithRect = MpPlaceCamToggle,
        })
        {
            FillColorFn = () =>
            {
                var b = MpCamBaseLit ? Over(Menu.MenuAccent with { A = 0.35f }, PanelColor()) : NeutralFill();
                return _mpCamMoveHover ? Over(TextColor() with { A = 0.08f }, b) : b;
            },
            CornerRadius = RoundRadius(MsIconW), PaddingX = 0f, PaddingY = 0f,
        },
        // no camera files: recessed (house rule — disabled = sunken, faint glyph, no click)
        new BubbleElement(MsCamMoveGlyph(() => (ColorRgba?)RecessedLabel(PanelColor())))
        {
            FillColorFn = () => RecessShade, CornerRadius = RoundRadius(MsIconW), PaddingX = 0f, PaddingY = 0f,
        });

    private HudElement MsCamMoveGlyph(Func<ColorRgba?>? tint) => new RowElement(new HudElement[]
    {
        new SpacerElement(0f, MsIconW),   // height strut: the bubble is exactly 28 high
        new CellElement(new RowElement(new HudElement[]
            {
                tint == null
                    ? new ImageElement(MpMovePng, MpPinGlyph, MpPinGlyph) { Live = true }
                    : new ImageElement(MpMovePng, MpPinGlyph, MpPinGlyph) { Live = true, Tint = tint },
            }, Gap: 0.01f, Justify: RowJustify.Center), Width: MsIconW),
    }, Gap: 0.01f, Justify: RowJustify.Center);

    // ── popover header glyph: white movie camera, pre-drawn 20 / 24 / 32 px (tools/icons/gen-camera-icon.py) ─────
    private static readonly int[] MpCamGlyphSizes = { 20, 24, 32 };
    private float _mpCamGlyphScale = -1f;
    private byte[]? _mpCamGlyphPicked;

    private byte[]? MpCamHeadPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpCamGlyphScale && _mpCamGlyphPicked != null) return _mpCamGlyphPicked;
        _mpCamGlyphScale = scale;
        float want = PlTileGlyph * scale;
        int pick = MpCamGlyphSizes[^1];
        foreach (int s in MpCamGlyphSizes) if (s >= want - 0.05f) { pick = s; break; }
        return _mpCamGlyphPicked = CachedPng("camera-" + Inv(pick) + ".png") ?? _mpCamGlyphPicked;
    }
}
