using System;
using Stellar.Abstractions.Domain;
using Stellar.PhotoStudio.Vmd;
using UnityEngine;
using UnityEngine.UI;

namespace Stellar.PhotoStudio;

// Motion Studio Place mode — the IN-WORLD GIZMO at the placed copy's feet (approved prototype §1; port of the Experiment Pose
// Editor's validated Move-mode gizmo, fix/raid-perf d945382 — rings / bones / IK left out):
//   white POINT with an accent rim (centre)      free drag on the ground (Shift: up / down)       → Side + Forward (Height)
//   red X / blue Z ARROWS = the ANCHOR's right / forward (user addendum: the same axes as the "X side" / "Z forward"
//     sliders, so the X arrow moves only Side), green Y arrow = world up                              → one offset each
//   yellow horizontal RING                       turn (Ctrl: 15° steps)                                → Turn
// CAMERA BASE target (.CameraBase.cs): the same handles at the base point; the point is drawn as a small movie-camera
// marker (white body, accent rim — prototype ms-place-camera.html) whose lens points back at the stage, plus a dashed
// white FACING line along the turned stage front (anchor yaw + Turn) — not a handle. The red arrow is the base's signed
// side axis (anchor-local −X), so it points the way + Side moves.
// A hovered handle lights up (lighter + thicker); while one drags the others dim. Drawn only in Place mode, hidden while
// Hide HUD is on (clean shots), at loading screens and outside the world. Input: .PlaceInput.cs; math: Place\GizmoMath.cs.
//
// Surface: our own root ScreenSpaceOverlay canvas, no CanvasScaler (1 unit = 1 screen px, y up = Input.mousePosition
// domain), HideAndDontSave + DontDestroyOnLoad (the framework UGuiInputBlocker recipe), sortingOrder 32748 = one BELOW the
// framework's Stellar floor 32749: above every game canvas, below every Stellar window, so a window over a handle wins both
// the picture and the click. ⚠️ Not 32749: the framework would classify the overlay as the 3D world and the sticky cursor
// would treat a handle press as a world click (ECS-Animation-Rukhanka.md "Sticky-cursor classification trap", in game 12-02).
// Handles are raycast targets, so the game's own "pointer over UI" checks see them.
//
// Cost: 40 Images built once (32 ring segments, 3 shafts, 3 filled heads, 2 point discs). Per rendered frame while shown:
// two camera matrix reads; the ~37 managed projections are SKIPPED when the camera, the pivot, the anchor yaw and the UI
// scale are all unchanged; RectTransform / colour writes only for what changed (≥ 0.25 px / 0.1°). 0 B per frame.
internal sealed partial class MotionStudio
{
    private const int PlOverlayOrder = 32748;
    private const int PlStellarMinOrder = 32749;   // framework UnityShieldInputReader.StellarMinSortingOrder (internal, mirrored)
    private const int PlDashes = 4;
    private const int PlRing = 0, PlDash = GizmoMath.RingSegs, PlShaft = PlDash + PlDashes, PlHead = PlShaft + 3, PlPtOut = PlHead + 3,
                      PlPtIn = PlPtOut + 1, PlCount = PlPtIn + 1;
    // Handle ids (hover / drag).
    private const int PlHPoint = 0, PlHX = 1, PlHY = 2, PlHZ = 3, PlHRing = 4;
    // Screen px at UI scale 1 (prototype: ring rx 56, arrows ~80, point r 9 + 3 rim).
    private const float PlRingPx = 56f, PlArrowPx = 82f, PlHeadLen = 14f, PlHeadW = 13f, PlShaftW = 4f, PlRingW = 3f, PlHotW = 2f,
                        PlPtOutPx = 24f, PlPtInPx = 15f, PlPtHot = 1.25f, PlHitPx = 8f,
                        PlCamPx = 38f, PlFaceLen = 0.95f, PlDashW = 2f;   // camera marker box, facing line (× arrow length)

    // Gizmo colours (prototype) — also the slider letters (.PlacePopover.cs).
    private static readonly ColorRgba PlaceAxisX = Rgb(0xff5555), PlaceAxisY = Rgb(0x55dd77), PlaceAxisZ = Rgb(0x5599ff),
                                      PlaceRing = Rgb(0xffd34d);

    private GameObject? _plRoot;
    private bool _plShown;
    private readonly GameObject?[] _plGo = new GameObject?[PlCount];
    private readonly RectTransform?[] _plRt = new RectTransform?[PlCount];
    private readonly Image?[] _plImg = new Image?[PlCount];
    // this frame: line i = (x0, y0) → (x1, y1); heads / points use (x1, y1) / (x0, y0) as their spot
    private readonly float[] _plX0 = new float[PlCount], _plY0 = new float[PlCount], _plX1 = new float[PlCount], _plY1 = new float[PlCount];
    private readonly bool[] _plOn = new bool[PlCount];
    // last applied
    private readonly float[] _plAx = new float[PlCount], _plAy = new float[PlCount], _plAl = new float[PlCount],
                             _plAa = new float[PlCount], _plAw = new float[PlCount];
    private readonly int[] _plAc = new int[PlCount];
    private readonly bool[] _plAOn = new bool[PlCount];
    private readonly double[] _plRx = new double[GizmoMath.RingSegs + 1], _plRy = new double[GizmoMath.RingSegs + 1];
    private readonly bool[] _plROn = new bool[GizmoMath.RingSegs + 1];
    private readonly V3[] _plAxis = new V3[4];      // [1] X = anchor right, [2] Y = up, [3] Z = anchor forward

    private GizmoProj _plPr, _plPrLast;
    private V3 _plPivot, _plPivLast;
    private double _plYawLast = double.NaN, _plRingR, _plMpp;
    private float _plCx, _plCy, _plUiScale = 1f, _plScaleLast = -1f;
    private bool _plGeoOk;      // the pivot projects in front of the camera (handles drawn)
    private bool _plGeoFresh;   // geometry computed since the gizmo showed (false = recompute next frame)
    private int _plHover = -1, _plDrag = -1;
    private Color _plAccent = Color.white;
    private ColorRgba _plAccentSrc;
    private Texture2D? _plDiscTex, _plTriTex, _plCamInTex, _plCamOutTex;
    private Sprite? _plDisc, _plTri, _plCamIn, _plCamOut;
    private bool _plPtCam;                        // the point images show the camera marker (sprites swapped)
    private bool _plCamFlip, _plCamFlipApplied;   // marker mirrored: its lens points LEFT on screen
    private Camera? _plCam;
    private Transform? _plCamTr;   // cached: every `.transform` read makes a new interop wrapper (an allocation)
    private int _plCamCheck;

    private Camera? MpPlCamera()
    {
        if (_plCam == null || ++_plCamCheck >= 60)
        {
            _plCamCheck = 0;
            var cam = Camera.main;
            if (cam != _plCam) { _plCam = cam; _plCamTr = cam == null ? null : cam.transform; }
        }
        return _plCam;
    }

    // ── build / destroy ───────────────────────────────────────────────────────────────────────────────────────────
    private void MpPlGzBuild()
    {
        try
        {
            var root = new GameObject("StellarPlaceGizmo") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(root);
            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = PlOverlayOrder;
            root.AddComponent<GraphicRaycaster>();
            MpPlSprites();
            // Sibling order = draw order: ring, shafts, heads, then the point on top.
            for (int i = 0; i < PlCount; i++)
            {
                bool head = i >= PlHead && i < PlPtOut, pt = i >= PlPtOut;
                var go = new GameObject(i < PlDash ? "Ring" : i < PlShaft ? "Facing" : i < PlHead ? "Shaft" : head ? "Head" : "Point");
                var rt = go.AddComponent<RectTransform>();   // FIRST (typeof(RectTransform) in the ctor doesn't bind under Il2CppInterop)
                go.transform.SetParent(root.transform, false);
                rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.zero;
                rt.pivot = pt ? new Vector2(0.5f, 0.5f) : head ? new Vector2(1f, 0.5f) : new Vector2(0f, 0.5f);
                var img = go.AddComponent<Image>();
                if (pt) img.sprite = _plDisc;
                else if (head) img.sprite = _plTri;
                img.raycastTarget = i < PlDash || i >= PlShaft;   // the game's EventSystem "over UI" checks see a handle
                go.SetActive(false);
                _plGo[i] = go; _plRt[i] = rt; _plImg[i] = img;
            }
            Array.Fill(_plAc, -1); Array.Fill(_plAl, -1f); Array.Fill(_plAw, -1f); Array.Fill(_plAOn, false);
            Array.Fill(_plAx, -1e9f); Array.Fill(_plAy, -1e9f); Array.Fill(_plAa, -1e9f);
            root.SetActive(false);
            _plRoot = root;
            _plShown = false;
            _plPtCam = false; _plCamFlipApplied = false;
            _plScaleLast = -1f;
        }
        catch (Exception ex) { _services.Log.Warning($"[MpStage] place: gizmo build failed {ApMsg(ex)}"); MpPlGzDestroy(); }
    }

    private void MpPlGzDestroy()
    {
        if (_plRoot != null) { try { UnityEngine.Object.Destroy(_plRoot); } catch { } }
        _plRoot = null;
        _plShown = false;
        Array.Clear(_plGo); Array.Clear(_plRt); Array.Clear(_plImg);
        foreach (var o in new UnityEngine.Object?[] { _plDisc, _plTri, _plCamIn, _plCamOut, _plDiscTex, _plTriTex, _plCamInTex, _plCamOutTex })
            if (o != null) { try { UnityEngine.Object.Destroy(o); } catch { } }
        _plDisc = _plTri = _plCamIn = _plCamOut = null; _plDiscTex = _plTriTex = _plCamInTex = _plCamOutTex = null;
    }

    private void MpPlGzShow(bool on)
    {
        if (on == _plShown || _plRoot == null) return;
        _plShown = on;
        _plGeoFresh = false;
        try { _plRoot.SetActive(on); } catch { }
    }

    // 32 px white anti-aliased disc (Image.color tints it) and a white triangle pointing +X (arrow head, tip at the
    // right edge). 4×4 supersampled alpha. Baked once, HideAndDontSave.
    private void MpPlSprites()
    {
        if (_plDisc != null && _plTri != null) return;
        const int S = 32, SS = 4;
        var disc = new Color[S * S];
        var tri = new Color[S * S];
        float c = S / 2f, r = S / 2f - 0.5f;
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                int inD = 0, inT = 0;
                for (int sy = 0; sy < SS; sy++)
                    for (int sx = 0; sx < SS; sx++)
                    {
                        float fx = x + (sx + 0.5f) / SS, fy = y + (sy + 0.5f) / SS;
                        if ((fx - c) * (fx - c) + (fy - c) * (fy - c) <= r * r) inD++;
                        float u = fx / S, v = (fy - c) / c;   // u 0..1 along the arrow, v −1..1 across
                        if (MathF.Abs(v) <= 1f - u) inT++;
                    }
                disc[y * S + x] = new Color(1f, 1f, 1f, inD / (float)(SS * SS));
                tri[y * S + x] = new Color(1f, 1f, 1f, inT / (float)(SS * SS));
            }
        _plDiscTex = MpPlTex(S, disc);
        _plTriTex = MpPlTex(S, tri);
        _plDisc = Sprite.Create(_plDiscTex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f);
        _plTri = Sprite.Create(_plTriTex, new Rect(0, 0, S, S), new Vector2(1f, 0.5f), 100f);
        _plDisc.hideFlags = HideFlags.HideAndDontSave;
        _plTri.hideFlags = HideFlags.HideAndDontSave;
        MpPlCamSprites();
    }

    // Camera marker, 32 px: body box + a lens hood flaring to the RIGHT (the prototype's marker). Fill = the shape; outline =
    // the shape grown by 2.5 px, drawn under it in the accent (both at the same rect, so the rim is even). 4×4 supersampled.
    private void MpPlCamSprites()
    {
        const int S = 32, SS = 4;
        var fill = new Color[S * S];
        var rim = new Color[S * S];
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                int inF = 0, inR = 0;
                for (int sy = 0; sy < SS; sy++)
                    for (int sx = 0; sx < SS; sx++)
                    {
                        float fx = x + (sx + 0.5f) / SS, fy = y + (sy + 0.5f) / SS;
                        if (MpPlCamShape(fx, fy, 0f)) inF++;
                        if (MpPlCamShape(fx, fy, 2.5f)) inR++;
                    }
                fill[y * S + x] = new Color(1f, 1f, 1f, inF / (float)(SS * SS));
                rim[y * S + x] = new Color(1f, 1f, 1f, inR / (float)(SS * SS));
            }
        _plCamInTex = MpPlTex(S, fill);
        _plCamOutTex = MpPlTex(S, rim);
        _plCamIn = Sprite.Create(_plCamInTex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f);
        _plCamOut = Sprite.Create(_plCamOutTex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f);
        _plCamIn.hideFlags = HideFlags.HideAndDontSave;
        _plCamOut.hideFlags = HideFlags.HideAndDontSave;
    }

    // Inside the camera silhouette grown by g: body x 3..20, y 10..22 (centre 16); hood x 20..29, half-height 2.5 → 6.5.
    private static bool MpPlCamShape(float x, float y, float g)
    {
        if (x >= 3f - g && x <= 20f + g && y >= 10f - g && y <= 22f + g) return true;
        if (x < 18f - g || x > 29f + g) return false;
        float hh = 2.5f + 4f * Math.Clamp((x - 20f) / 9f, 0f, 1f) + g;
        return MathF.Abs(y - 16f) <= hh;
    }

    // Point images ↔ the target: disc (copy) or camera marker (camera base). Cold (a target switch); sizes re-applied.
    private void MpPlPointLook()
    {
        if (_plPtCam == _plCamBase || _plImg[PlPtOut] == null) return;
        _plPtCam = _plCamBase;
        _plImg[PlPtOut]!.sprite = _plPtCam ? _plCamOut : _plDisc;
        _plImg[PlPtIn]!.sprite = _plPtCam ? _plCamIn : _plDisc;
        _plAw[PlPtOut] = _plAw[PlPtIn] = -1f;
        _plAc[PlPtOut] = _plAc[PlPtIn] = -1;
    }

    private static Texture2D MpPlTex(int s, Color[] px)
    {
        var t = new Texture2D(s, s, TextureFormat.RGBA32, false)
        { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        t.SetPixels(px);
        t.Apply();
        return t;
    }

    // ── geometry (only when something moved) ──────────────────────────────────────────────────────────────────────
    private void MpPlGzGeometry(Camera cam, MpPlace p)
    {
        Matrix4x4 v = cam.worldToCameraMatrix, pm = cam.projectionMatrix;
        MpPlFill(ref _plPr, pm, v, cam.pixelRect);
        var pivot = p.Pivot;
        // the camera base's facing line turns with Turn: part of the "moved" key (0 for a copy — no line)
        double faceYaw = _plCamBase ? p.AnchorYaw + p.Turn + 1000.0 : p.AnchorYaw;
        if (_plGeoFresh && _plPr.SameAs(_plPrLast) && pivot.X == _plPivLast.X && pivot.Y == _plPivLast.Y && pivot.Z == _plPivLast.Z
            && faceYaw == _plYawLast && _plUiScale == _plScaleLast) return;   // nothing moved: last frame's geometry stands
        _plGeoFresh = true;
        _plPrLast = _plPr; _plPivLast = pivot; _plYawLast = faceYaw; _plScaleLast = _plUiScale;
        _plPivot = pivot;
        Array.Fill(_plOn, false);
        _plGeoOk = _plPr.Project(pivot, out double cx, out double cy, out double w);
        if (!_plGeoOk) return;
        _plCx = (float)cx; _plCy = (float)cy;
        _plMpp = _plPr.MetresPerPx(w);
        _plRingR = PlRingPx * _plUiScale * _plMpp;
        _plAxis[PlHX] = p.SideAxis; _plAxis[PlHY] = PlaceMath.Up; _plAxis[PlHZ] = PlaceMath.Forward(p.AnchorYaw);
        // ring: 33 projected points → 32 segments round world up
        GizmoMath.RingBasis(PlaceMath.Up, out var u, out var vv);
        for (int s = 0; s <= GizmoMath.RingSegs; s++)
            _plROn[s] = _plPr.Project(GizmoMath.RingPoint(pivot, u, vv, _plRingR, s * (2.0 * Math.PI / GizmoMath.RingSegs)),
                                      out _plRx[s], out _plRy[s], out _);
        for (int s = 0; s < GizmoMath.RingSegs; s++)
        {
            _plOn[PlRing + s] = _plROn[s] && _plROn[s + 1];
            MpPlSet(PlRing + s, _plRx[s], _plRy[s], _plRx[s + 1], _plRy[s + 1]);
        }
        // arrows: hidden within ~8° of the view direction
        var cp = _plCamTr != null ? _plCamTr.position : Vector3.zero;
        var view = (pivot - new V3(cp.x, cp.y, cp.z)).Norm();
        double len = PlArrowPx * _plUiScale * _plMpp;
        for (int a = 0; a < 3; a++)
        {
            int h = PlHX + a;
            var axis = _plAxis[h];
            double tx = 0, ty = 0;
            bool on = Math.Abs(V3.Dot(axis, view)) < GizmoMath.ArrowHideCos
                      && _plPr.Project(pivot + axis * len, out tx, out ty, out _)
                      && (tx - cx) * (tx - cx) + (ty - cy) * (ty - cy) > 4.0 * _plUiScale * _plUiScale;
            if (!on) continue;
            _plOn[PlShaft + a] = _plOn[PlHead + a] = true;
            // the shaft stops inside the head (a 4 px shaft would poke out of the triangle's point)
            double sl = Math.Sqrt((tx - cx) * (tx - cx) + (ty - cy) * (ty - cy)), f = Math.Max(0.0, 1.0 - 0.7 * PlHeadLen * _plUiScale / sl);
            MpPlSet(PlShaft + a, cx, cy, cx + (tx - cx) * f, cy + (ty - cy) * f);
            MpPlSet(PlHead + a, cx, cy, tx, ty);
        }
        if (_plCamBase) MpPlFacing(p, pivot, len, cx);
        _plOn[PlPtOut] = _plOn[PlPtIn] = true;
        MpPlSet(PlPtOut, cx, cy, cx, cy);
        MpPlSet(PlPtIn, cx, cy, cx, cy);
    }

    // Camera base: 4 dashes along the turned stage front, from just outside the marker to PlFaceLen × the arrow length; the
    // marker's lens points the other way (the camera looks back at the stage) → mirrored when the front runs right on screen.
    private void MpPlFacing(MpPlace p, V3 pivot, double len, double cx)
    {
        var f = PlaceMath.Forward(p.AnchorYaw + p.Turn);
        double total = len * PlFaceLen, step = total / (2 * PlDashes);
        double t0 = PlCamPx * 0.5 * _plUiScale * _plMpp;
        for (int k = 0; k < PlDashes; k++)
        {
            double a = t0 + (total - t0) * (2 * k) / (2.0 * PlDashes - 1), b = a + step;
            bool on = _plPr.Project(pivot + f * a, out double x0, out double y0, out _)
                      & _plPr.Project(pivot + f * b, out double x1, out double y1, out _);
            _plOn[PlDash + k] = on;
            if (on) MpPlSet(PlDash + k, x0, y0, x1, y1);
        }
        if (_plPr.Project(pivot + f * total, out double fx, out _, out _)) _plCamFlip = fx > cx;
    }

    private void MpPlSet(int i, double x0, double y0, double x1, double y1)
    {
        _plX0[i] = (float)x0; _plY0[i] = (float)y0; _plX1[i] = (float)x1; _plY1[i] = (float)y1;
    }

    // VP = projectionMatrix · worldToCameraMatrix, rows 0, 1, 3 (z is not needed) + the camera pixel rect.
    private static void MpPlFill(ref GizmoProj g, Matrix4x4 p, Matrix4x4 v, Rect pr)
    {
        g.M00 = (double)p.m00 * v.m00 + (double)p.m01 * v.m10 + (double)p.m02 * v.m20 + (double)p.m03 * v.m30;
        g.M01 = (double)p.m00 * v.m01 + (double)p.m01 * v.m11 + (double)p.m02 * v.m21 + (double)p.m03 * v.m31;
        g.M02 = (double)p.m00 * v.m02 + (double)p.m01 * v.m12 + (double)p.m02 * v.m22 + (double)p.m03 * v.m32;
        g.M03 = (double)p.m00 * v.m03 + (double)p.m01 * v.m13 + (double)p.m02 * v.m23 + (double)p.m03 * v.m33;
        g.M10 = (double)p.m10 * v.m00 + (double)p.m11 * v.m10 + (double)p.m12 * v.m20 + (double)p.m13 * v.m30;
        g.M11 = (double)p.m10 * v.m01 + (double)p.m11 * v.m11 + (double)p.m12 * v.m21 + (double)p.m13 * v.m31;
        g.M12 = (double)p.m10 * v.m02 + (double)p.m11 * v.m12 + (double)p.m12 * v.m22 + (double)p.m13 * v.m32;
        g.M13 = (double)p.m10 * v.m03 + (double)p.m11 * v.m13 + (double)p.m12 * v.m23 + (double)p.m13 * v.m33;
        g.M30 = (double)p.m30 * v.m00 + (double)p.m31 * v.m10 + (double)p.m32 * v.m20 + (double)p.m33 * v.m30;
        g.M31 = (double)p.m30 * v.m01 + (double)p.m31 * v.m11 + (double)p.m32 * v.m21 + (double)p.m33 * v.m31;
        g.M32 = (double)p.m30 * v.m02 + (double)p.m31 * v.m12 + (double)p.m32 * v.m22 + (double)p.m33 * v.m32;
        g.M33 = (double)p.m30 * v.m03 + (double)p.m31 * v.m13 + (double)p.m32 * v.m23 + (double)p.m33 * v.m33;
        g.Fy = p.m11;   // the projection's OWN vertical scale → MetresPerPx
        g.Rx = pr.x; g.Ry = pr.y; g.Pw = pr.width; g.Ph = pr.height;
    }

    // ── apply (writes only what changed) ──────────────────────────────────────────────────────────────────────────
    private static int MpPlHandleOf(int i) =>
        i < PlDash ? PlHRing : i < PlShaft ? -1 : i < PlHead ? PlHX + (i - PlShaft) : i < PlPtOut ? PlHX + (i - PlHead) : PlHPoint;

    private void MpPlGzApply()
    {
        var a = Menu.MenuAccent;
        if (a != _plAccentSrc) { _plAccentSrc = a; _plAccent = new Color(a.R, a.G, a.B, 1f); Array.Fill(_plAc, -1); }
        int hot = _plDrag >= 0 ? _plDrag : _plHover;
        float k = Math.Max(1f, _plUiScale);
        MpPlPointLook();
        if (_plPtCam && _plCamFlip != _plCamFlipApplied && _plRt[PlPtOut] != null)
        {
            _plCamFlipApplied = _plCamFlip;
            var sc = new Vector3(_plCamFlip ? -1f : 1f, 1f, 1f);
            _plRt[PlPtOut]!.localScale = sc;
            _plRt[PlPtIn]!.localScale = sc;
        }
        for (int i = 0; i < PlCount; i++)
        {
            var rt = _plRt[i];
            if (rt == null) continue;
            bool on = _plGeoOk && _plOn[i];
            if (on != _plAOn[i]) { _plAOn[i] = on; _plGo[i]!.SetActive(on); }
            if (!on) continue;
            int h = MpPlHandleOf(i);
            int state = h == hot ? 1 : _plDrag >= 0 ? 2 : 0;   // 0 normal · 1 hot · 2 dimmed (another handle drags)
            bool line = i < PlHead, head = i >= PlHead && i < PlPtOut;
            float ax = line ? _plX0[i] : _plX1[i], ay = line ? _plY0[i] : _plY1[i];
            float len, wid, ang = 0f;
            if (line || head)
            {
                float dx = _plX1[i] - _plX0[i], dy = _plY1[i] - _plY0[i];
                ang = MathF.Atan2(dy, dx) * (180f / MathF.PI);
                len = line ? MathF.Sqrt(dx * dx + dy * dy) : PlHeadLen * _plUiScale * (state == 1 ? 1.15f : 1f);
                wid = line ? (i >= PlDash && i < PlShaft ? PlDashW : (i < PlDash ? PlRingW : PlShaftW) + (state == 1 ? PlHotW : 0f)) * k
                           : PlHeadW * _plUiScale * (state == 1 ? 1.15f : 1f);
            }
            else len = wid = (_plPtCam ? PlCamPx : i == PlPtOut ? PlPtOutPx : PlPtInPx) * _plUiScale * (state == 1 ? PlPtHot : 1f);
            if (Math.Abs(ax - _plAx[i]) > 0.25f || Math.Abs(ay - _plAy[i]) > 0.25f)
            { _plAx[i] = ax; _plAy[i] = ay; rt.anchoredPosition = new Vector2(ax, ay); }
            if (Math.Abs(len - _plAl[i]) > 0.25f || wid != _plAw[i]) { _plAl[i] = len; _plAw[i] = wid; rt.sizeDelta = new Vector2(len, wid); }
            if (Math.Abs(ang - _plAa[i]) > 0.1f) { _plAa[i] = ang; rt.localRotation = Quaternion.Euler(0f, 0f, ang); }
            if (state != _plAc[i]) { _plAc[i] = state; _plImg[i]!.color = MpPlColor(i, h, state); }
        }
    }

    private Color MpPlColor(int i, int h, int state)
    {
        if (i == PlPtIn) return new Color(1f, 1f, 1f, state == 2 ? 0.35f : 1f);
        if (h < 0) return new Color(1f, 1f, 1f, state == 2 ? 0.3f : 0.85f);   // the camera base's facing dashes
        ColorRgba c = h switch { PlHX => PlaceAxisX, PlHY => PlaceAxisY, PlHZ => PlaceAxisZ, PlHRing => PlaceRing, _ => default };
        var u = h == PlHPoint ? _plAccent : new Color(c.R, c.G, c.B, 1f);
        if (state == 1) u = Color.Lerp(u, Color.white, 0.45f);
        else if (state == 2) u.a = 0.3f;
        return u;
    }
}
