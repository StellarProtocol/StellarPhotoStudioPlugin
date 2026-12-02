using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;
using UnityEngine;
using UnityEngine.UI;

namespace Stellar.PhotoStudio;

/// <summary>Something the place gizmo moves: an ANCHOR (feet + facing) and four offsets in the anchor's own frame
/// (PlaceMath.cs). Motion Studio's copies / camera base (MotionStudio.Place.cs MpPlace) and Photo Studio's Pose › PLACE
/// person (Plugin.PosePlaceGizmo.cs) each keep one; the gizmo reads it every frame and writes the offsets while a handle
/// drags.</summary>
internal class PlaceState
{
    public bool HasAnchor;
    public V3 Anchor;              // feet, world
    public double AnchorYaw;       // degrees
    public double Side, Fwd, Up, Turn;
    // per target: copies ±50 m (PlaceMath), the camera base its CAMERA-panel ranges + the flipped side axis
    public double SideSign = 1.0, SideMax = PlaceMath.SideMax, FwdMax = PlaceMath.FwdMax, UpMax = PlaceMath.UpMax;
    public V3 Pivot => PlaceMath.World(Anchor, AnchorYaw, Side, Fwd, Up, SideSign);
    public V3 SideAxis => PlaceMath.SideAxis(AnchorYaw, SideSign);
    public bool Off => PlaceMath.IsOffset(Side, Fwd, Up, Turn);
}

// The IN-WORLD PLACE GIZMO at a placed thing's feet — shared by Motion Studio's Place mode (approved prototype
// ms-place-copy.html; MotionStudio.Place*.cs host it) and Photo Studio's Pose › PLACE "Move in world" (approved prototype
// ps-place-person.html; Plugin.PosePlaceGizmo.cs). Port of the Experiment Pose Editor's validated Move-mode gizmo
// (fix/raid-perf d945382 — rings / bones / IK left out), extracted from MotionStudio.PlaceGizmo.cs / .PlaceInput.cs
// (12-02) so both hosts draw and drag the same handles:
//   white POINT with an accent rim (centre)      free drag on the ground (Shift: up / down)       → Side + Forward (Height)
//   red X / blue Z ARROWS = the ANCHOR's right / forward (user addendum: the same axes as the "X side" / "Z forward"
//     sliders, so the X arrow moves only Side), green Y arrow = world up                              → one offset each
//   yellow horizontal RING                       turn (Ctrl: 15° steps)                                → Turn
// CAMERA MARKER mode (Motion Studio's camera base): the same handles; the point is drawn as a small movie-camera marker
// (white body, accent rim — prototype ms-place-camera.html) whose lens points back at the stage, plus a dashed white FACING
// line along the turned stage front (anchor yaw + Turn) — not a handle. The red arrow is the state's signed side axis.
// A hovered handle lights up (lighter + thicker); while one drags the others dim. The HOST decides when it shows (its mode
// on, Hide HUD, loading screens…), owns the frame source and calls Frame once per rendered frame; Hide() takes it down.
//
// Surface: our own root ScreenSpaceOverlay canvas, no CanvasScaler (1 unit = 1 screen px, y up = Input.mousePosition
// domain), HideAndDontSave + DontDestroyOnLoad (the framework UGuiInputBlocker recipe), sortingOrder 32748 = one BELOW the
// framework's Stellar floor 32749: above every game canvas, below every Stellar window, so a window over a handle wins both
// the picture and the click. ⚠️ Not 32749: the framework would classify the overlay as the 3D world and the sticky cursor
// would treat a handle press as a world click (ECS-Animation-Rukhanka.md "Sticky-cursor classification trap", in game 12-02).
// Handles are raycast targets, so the game's own "pointer over UI" checks see them.
//
// Cost: 40 Images built once (32 ring segments, 4 dashes, 3 shafts, 3 filled heads, 2 point discs). Per rendered frame while
// shown: two camera matrix reads; the ~37 managed projections are SKIPPED when the camera, the pivot, the anchor yaw and the
// UI scale are all unchanged; RectTransform / colour writes only for what changed (≥ 0.25 px / 0.1°). 0 B per frame.
internal sealed partial class PlaceGizmo
{
    private const int OverlayOrder = 32748;
    private const int StellarMinOrder = 32749;   // framework UnityShieldInputReader.StellarMinSortingOrder (internal, mirrored)
    private const int Dashes = 4;
    private const int IRing = 0, IDash = GizmoMath.RingSegs, IShaft = IDash + Dashes, IHead = IShaft + 3, IPtOut = IHead + 3,
                      IPtIn = IPtOut + 1, ICount = IPtIn + 1;
    // Handle ids (hover / drag).
    private const int HPoint = 0, HX = 1, HY = 2, HZ = 3, HRing = 4;
    // Screen px at UI scale 1 (prototype: ring rx 56, arrows ~80, point r 9 + 3 rim).
    private const float RingPx = 56f, ArrowPx = 82f, HeadLen = 14f, HeadW = 13f, ShaftW = 4f, RingW = 3f, HotW = 2f,
                        PtOutPx = 24f, PtInPx = 15f, PtHot = 1.25f, HitPx = 8f,
                        CamPx = 38f, FaceLen = 0.95f, DashW = 2f;   // camera marker box, facing line (× arrow length)

    // Gizmo colours (prototype) — also the hosts' slider letters (X red / Z blue / Y green).
    public static readonly ColorRgba AxisX = Rgb(0xff5555), AxisY = Rgb(0x55dd77), AxisZ = Rgb(0x5599ff), RingColor = Rgb(0xffd34d);

    private readonly IPluginServices _services;
    private readonly string _tag;   // log prefix, e.g. "[MpStage] place:"

    /// <summary>A drag frame changed the state's offsets (the host writes them to its target).</summary>
    public Action? Changed;
    /// <summary>A drag ended (the host shows the final values at once).</summary>
    public Action? DragEnded;

    private GameObject? _root;
    private bool _shown;
    private readonly GameObject?[] _go = new GameObject?[ICount];
    private readonly RectTransform?[] _rt = new RectTransform?[ICount];
    private readonly Image?[] _img = new Image?[ICount];
    // this frame: line i = (x0, y0) → (x1, y1); heads / points use (x1, y1) / (x0, y0) as their spot
    private readonly float[] _x0 = new float[ICount], _y0 = new float[ICount], _x1 = new float[ICount], _y1 = new float[ICount];
    private readonly bool[] _on = new bool[ICount];
    // last applied
    private readonly float[] _ax = new float[ICount], _ay = new float[ICount], _al = new float[ICount],
                             _aa = new float[ICount], _aw = new float[ICount];
    private readonly int[] _ac = new int[ICount];
    private readonly bool[] _aOn = new bool[ICount];
    private readonly double[] _rx = new double[GizmoMath.RingSegs + 1], _ry = new double[GizmoMath.RingSegs + 1];
    private readonly bool[] _rOn = new bool[GizmoMath.RingSegs + 1];
    private readonly V3[] _axis = new V3[4];      // [1] X = anchor right, [2] Y = up, [3] Z = anchor forward

    private GizmoProj _pr, _prLast;
    private V3 _pivot, _pivLast;
    private double _yawLast = double.NaN, _ringR, _mpp;
    private float _cx, _cy, _uiScale = 1f, _scaleLast = -1f;
    private bool _geoOk;      // the pivot projects in front of the camera (handles drawn)
    private bool _geoFresh;   // geometry computed since the gizmo showed (false = recompute next frame)
    private int _hover = -1, _drag = -1;
    private Color _accent = Color.white;
    private ColorRgba _accentSrc;
    private Texture2D? _discTex, _triTex, _camInTex, _camOutTex;
    private Sprite? _disc, _tri, _camIn, _camOut;
    private bool _camMarker;                  // this frame's state is drawn as the camera marker (host's choice)
    private bool _ptCam;                      // the point images show the camera marker (sprites swapped)
    private bool _camFlip, _camFlipApplied;   // marker mirrored: its lens points LEFT on screen
    private Camera? _cam;
    private Transform? _camTr;   // cached: every `.transform` read makes a new interop wrapper (an allocation)
    private int _camCheck;

    public PlaceGizmo(IPluginServices services, string mouseViewKey, string logTag)
    {
        _services = services;
        _tag = logTag;
        _mouseAddLua = $"pcall(function() local m = Z.UIMgr if m then m:AddShowMouseView('{mouseViewKey}') end end)";
        _mouseRemoveLua = $"pcall(function() local m = Z.UIMgr if m then m:RemoveShowMouseView('{mouseViewKey}') end end)";
    }

    /// <summary>The overlay is up this frame.</summary>
    public bool Shown => _shown;
    /// <summary>A handle is being dragged.</summary>
    public bool Dragging => _drag >= 0;
    /// <summary>A handle is under the pointer or dragging — the host's own camera input must leave the pointer alone.</summary>
    public bool Hot => _shown && (_hover >= 0 || _drag >= 0);
    /// <summary>The camera's transform, refreshed with <see cref="Camera"/> (null before the first call).</summary>
    public Transform? CameraTransform => _camTr;

    /// <summary>The main camera, re-checked every 60 calls (Camera.main is a scene search).</summary>
    public Camera? Camera()
    {
        if (_cam == null || ++_camCheck >= 60)
        {
            _camCheck = 0;
            var cam = UnityEngine.Camera.main;
            if (cam != _cam) { _cam = cam; _camTr = cam == null ? null : cam.transform; }
        }
        return _cam;
    }

    private static ColorRgba Rgb(uint rgb) => new(((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f, 1f);

    private static string Msg(Exception ex) =>
        ex is System.Reflection.TargetInvocationException { InnerException: { } i } ? $"{i.GetType().Name}: {i.Message}" : $"{ex.GetType().Name}: {ex.Message}";

    // ── build / destroy ───────────────────────────────────────────────────────────────────────────────────────────
    private void Build()
    {
        try
        {
            var root = new GameObject("StellarPlaceGizmo") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(root);
            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = OverlayOrder;
            root.AddComponent<GraphicRaycaster>();
            Sprites();
            // Sibling order = draw order: ring, shafts, heads, then the point on top.
            for (int i = 0; i < ICount; i++)
            {
                bool head = i >= IHead && i < IPtOut, pt = i >= IPtOut;
                var go = new GameObject(i < IDash ? "Ring" : i < IShaft ? "Facing" : i < IHead ? "Shaft" : head ? "Head" : "Point");
                var rt = go.AddComponent<RectTransform>();   // FIRST (typeof(RectTransform) in the ctor doesn't bind under Il2CppInterop)
                go.transform.SetParent(root.transform, false);
                rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.zero;
                rt.pivot = pt ? new Vector2(0.5f, 0.5f) : head ? new Vector2(1f, 0.5f) : new Vector2(0f, 0.5f);
                var img = go.AddComponent<Image>();
                if (pt) img.sprite = _disc;
                else if (head) img.sprite = _tri;
                img.raycastTarget = i < IDash || i >= IShaft;   // the game's EventSystem "over UI" checks see a handle
                go.SetActive(false);
                _go[i] = go; _rt[i] = rt; _img[i] = img;
            }
            Array.Fill(_ac, -1); Array.Fill(_al, -1f); Array.Fill(_aw, -1f); Array.Fill(_aOn, false);
            Array.Fill(_ax, -1e9f); Array.Fill(_ay, -1e9f); Array.Fill(_aa, -1e9f);
            root.SetActive(false);
            _root = root;
            _shown = false;
            _ptCam = false; _camFlipApplied = false;
            _scaleLast = -1f;
        }
        catch (Exception ex) { _services.Log.Warning($"{_tag} gizmo build failed {Msg(ex)}"); Destroy(); }
    }

    /// <summary>Takes the overlay down for good (dispose): hidden first, then every object destroyed.</summary>
    public void Destroy()
    {
        Hide();
        if (_root != null) { try { UnityEngine.Object.Destroy(_root); } catch { } }
        _root = null;
        _shown = false;
        Array.Clear(_go); Array.Clear(_rt); Array.Clear(_img);
        foreach (var o in new UnityEngine.Object?[] { _disc, _tri, _camIn, _camOut, _discTex, _triTex, _camInTex, _camOutTex })
            if (o != null) { try { UnityEngine.Object.Destroy(o); } catch { } }
        _disc = _tri = _camIn = _camOut = null; _discTex = _triTex = _camInTex = _camOutTex = null;
    }

    private void Show(bool on)
    {
        if (on == _shown || _root == null) return;
        _shown = on;
        _geoFresh = false;
        try { _root.SetActive(on); } catch { }
    }

    // 32 px white anti-aliased disc (Image.color tints it) and a white triangle pointing +X (arrow head, tip at the
    // right edge). 4×4 supersampled alpha. Baked once, HideAndDontSave.
    private void Sprites()
    {
        if (_disc != null && _tri != null) return;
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
        _discTex = Tex(S, disc);
        _triTex = Tex(S, tri);
        _disc = Sprite.Create(_discTex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f);
        _tri = Sprite.Create(_triTex, new Rect(0, 0, S, S), new Vector2(1f, 0.5f), 100f);
        _disc.hideFlags = HideFlags.HideAndDontSave;
        _tri.hideFlags = HideFlags.HideAndDontSave;
        CamSprites();
    }

    // Camera marker, 32 px: body box + a lens hood flaring to the RIGHT (the prototype's marker). Fill = the shape; outline =
    // the shape grown by 2.5 px, drawn under it in the accent (both at the same rect, so the rim is even). 4×4 supersampled.
    private void CamSprites()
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
                        if (CamShape(fx, fy, 0f)) inF++;
                        if (CamShape(fx, fy, 2.5f)) inR++;
                    }
                fill[y * S + x] = new Color(1f, 1f, 1f, inF / (float)(SS * SS));
                rim[y * S + x] = new Color(1f, 1f, 1f, inR / (float)(SS * SS));
            }
        _camInTex = Tex(S, fill);
        _camOutTex = Tex(S, rim);
        _camIn = Sprite.Create(_camInTex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f);
        _camOut = Sprite.Create(_camOutTex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f);
        _camIn.hideFlags = HideFlags.HideAndDontSave;
        _camOut.hideFlags = HideFlags.HideAndDontSave;
    }

    // Inside the camera silhouette grown by g: body x 3..20, y 10..22 (centre 16); hood x 20..29, half-height 2.5 → 6.5.
    private static bool CamShape(float x, float y, float g)
    {
        if (x >= 3f - g && x <= 20f + g && y >= 10f - g && y <= 22f + g) return true;
        if (x < 18f - g || x > 29f + g) return false;
        float hh = 2.5f + 4f * Math.Clamp((x - 20f) / 9f, 0f, 1f) + g;
        return MathF.Abs(y - 16f) <= hh;
    }

    // Point images ↔ the target: disc (a person / copy) or camera marker (camera base). Cold (a target switch); sizes re-applied.
    private void PointLook()
    {
        if (_ptCam == _camMarker || _img[IPtOut] == null) return;
        _ptCam = _camMarker;
        _img[IPtOut]!.sprite = _ptCam ? _camOut : _disc;
        _img[IPtIn]!.sprite = _ptCam ? _camIn : _disc;
        _aw[IPtOut] = _aw[IPtIn] = -1f;
        _ac[IPtOut] = _ac[IPtIn] = -1;
    }

    private static Texture2D Tex(int s, Color[] px)
    {
        var t = new Texture2D(s, s, TextureFormat.RGBA32, false)
        { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        t.SetPixels(px);
        t.Apply();
        return t;
    }

    // ── geometry (only when something moved) ──────────────────────────────────────────────────────────────────────
    private void Geometry(Camera cam, PlaceState p)
    {
        Matrix4x4 v = cam.worldToCameraMatrix, pm = cam.projectionMatrix;
        Fill(ref _pr, pm, v, cam.pixelRect);
        var pivot = p.Pivot;
        // the camera marker's facing line turns with Turn: part of the "moved" key (anchor yaw only otherwise — no line)
        double faceYaw = _camMarker ? p.AnchorYaw + p.Turn + 1000.0 : p.AnchorYaw;
        if (_geoFresh && _pr.SameAs(_prLast) && pivot.X == _pivLast.X && pivot.Y == _pivLast.Y && pivot.Z == _pivLast.Z
            && faceYaw == _yawLast && _uiScale == _scaleLast) return;   // nothing moved: last frame's geometry stands
        _geoFresh = true;
        _prLast = _pr; _pivLast = pivot; _yawLast = faceYaw; _scaleLast = _uiScale;
        _pivot = pivot;
        Array.Fill(_on, false);
        _geoOk = _pr.Project(pivot, out double cx, out double cy, out double w);
        if (!_geoOk) return;
        _cx = (float)cx; _cy = (float)cy;
        _mpp = _pr.MetresPerPx(w);
        _ringR = RingPx * _uiScale * _mpp;
        _axis[HX] = p.SideAxis; _axis[HY] = PlaceMath.Up; _axis[HZ] = PlaceMath.Forward(p.AnchorYaw);
        // ring: 33 projected points → 32 segments round world up
        GizmoMath.RingBasis(PlaceMath.Up, out var u, out var vv);
        for (int s = 0; s <= GizmoMath.RingSegs; s++)
            _rOn[s] = _pr.Project(GizmoMath.RingPoint(pivot, u, vv, _ringR, s * (2.0 * Math.PI / GizmoMath.RingSegs)),
                                  out _rx[s], out _ry[s], out _);
        for (int s = 0; s < GizmoMath.RingSegs; s++)
        {
            _on[IRing + s] = _rOn[s] && _rOn[s + 1];
            Set(IRing + s, _rx[s], _ry[s], _rx[s + 1], _ry[s + 1]);
        }
        // arrows: hidden within ~8° of the view direction
        var cp = _camTr != null ? _camTr.position : Vector3.zero;
        var view = (pivot - new V3(cp.x, cp.y, cp.z)).Norm();
        double len = ArrowPx * _uiScale * _mpp;
        for (int a = 0; a < 3; a++)
        {
            int h = HX + a;
            var axis = _axis[h];
            double tx = 0, ty = 0;
            bool on = Math.Abs(V3.Dot(axis, view)) < GizmoMath.ArrowHideCos
                      && _pr.Project(pivot + axis * len, out tx, out ty, out _)
                      && (tx - cx) * (tx - cx) + (ty - cy) * (ty - cy) > 4.0 * _uiScale * _uiScale;
            if (!on) continue;
            _on[IShaft + a] = _on[IHead + a] = true;
            // the shaft stops inside the head (a 4 px shaft would poke out of the triangle's point)
            double sl = Math.Sqrt((tx - cx) * (tx - cx) + (ty - cy) * (ty - cy)), f = Math.Max(0.0, 1.0 - 0.7 * HeadLen * _uiScale / sl);
            Set(IShaft + a, cx, cy, cx + (tx - cx) * f, cy + (ty - cy) * f);
            Set(IHead + a, cx, cy, tx, ty);
        }
        if (_camMarker) Facing(p, pivot, len, cx);
        _on[IPtOut] = _on[IPtIn] = true;
        Set(IPtOut, cx, cy, cx, cy);
        Set(IPtIn, cx, cy, cx, cy);
    }

    // Camera marker: 4 dashes along the turned stage front, from just outside the marker to FaceLen × the arrow length; the
    // marker's lens points the other way (the camera looks back at the stage) → mirrored when the front runs right on screen.
    private void Facing(PlaceState p, V3 pivot, double len, double cx)
    {
        var f = PlaceMath.Forward(p.AnchorYaw + p.Turn);
        double total = len * FaceLen, step = total / (2 * Dashes);
        double t0 = CamPx * 0.5 * _uiScale * _mpp;
        for (int k = 0; k < Dashes; k++)
        {
            double a = t0 + (total - t0) * (2 * k) / (2.0 * Dashes - 1), b = a + step;
            bool on = _pr.Project(pivot + f * a, out double x0, out double y0, out _)
                      & _pr.Project(pivot + f * b, out double x1, out double y1, out _);
            _on[IDash + k] = on;
            if (on) Set(IDash + k, x0, y0, x1, y1);
        }
        if (_pr.Project(pivot + f * total, out double fx, out _, out _)) _camFlip = fx > cx;
    }

    private void Set(int i, double x0, double y0, double x1, double y1)
    {
        _x0[i] = (float)x0; _y0[i] = (float)y0; _x1[i] = (float)x1; _y1[i] = (float)y1;
    }

    // VP = projectionMatrix · worldToCameraMatrix, rows 0, 1, 3 (z is not needed) + the camera pixel rect.
    private static void Fill(ref GizmoProj g, Matrix4x4 p, Matrix4x4 v, Rect pr)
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
    private static int HandleOf(int i) =>
        i < IDash ? HRing : i < IShaft ? -1 : i < IHead ? HX + (i - IShaft) : i < IPtOut ? HX + (i - IHead) : HPoint;

    private void Apply(ColorRgba accent)
    {
        if (accent != _accentSrc) { _accentSrc = accent; _accent = new Color(accent.R, accent.G, accent.B, 1f); Array.Fill(_ac, -1); }
        int hot = _drag >= 0 ? _drag : _hover;
        float k = Math.Max(1f, _uiScale);
        PointLook();
        if (_ptCam && _camFlip != _camFlipApplied && _rt[IPtOut] != null)
        {
            _camFlipApplied = _camFlip;
            var sc = new Vector3(_camFlip ? -1f : 1f, 1f, 1f);
            _rt[IPtOut]!.localScale = sc;
            _rt[IPtIn]!.localScale = sc;
        }
        for (int i = 0; i < ICount; i++)
        {
            var rt = _rt[i];
            if (rt == null) continue;
            bool on = _geoOk && _on[i];
            if (on != _aOn[i]) { _aOn[i] = on; _go[i]!.SetActive(on); }
            if (!on) continue;
            int h = HandleOf(i);
            int state = h == hot ? 1 : _drag >= 0 ? 2 : 0;   // 0 normal · 1 hot · 2 dimmed (another handle drags)
            bool line = i < IHead, head = i >= IHead && i < IPtOut;
            float ax = line ? _x0[i] : _x1[i], ay = line ? _y0[i] : _y1[i];
            float len, wid, ang = 0f;
            if (line || head)
            {
                float dx = _x1[i] - _x0[i], dy = _y1[i] - _y0[i];
                ang = MathF.Atan2(dy, dx) * (180f / MathF.PI);
                len = line ? MathF.Sqrt(dx * dx + dy * dy) : HeadLen * _uiScale * (state == 1 ? 1.15f : 1f);
                wid = line ? (i >= IDash && i < IShaft ? DashW : (i < IDash ? RingW : ShaftW) + (state == 1 ? HotW : 0f)) * k
                           : HeadW * _uiScale * (state == 1 ? 1.15f : 1f);
            }
            else len = wid = (_ptCam ? CamPx : i == IPtOut ? PtOutPx : PtInPx) * _uiScale * (state == 1 ? PtHot : 1f);
            if (Math.Abs(ax - _ax[i]) > 0.25f || Math.Abs(ay - _ay[i]) > 0.25f)
            { _ax[i] = ax; _ay[i] = ay; rt.anchoredPosition = new Vector2(ax, ay); }
            if (Math.Abs(len - _al[i]) > 0.25f || wid != _aw[i]) { _al[i] = len; _aw[i] = wid; rt.sizeDelta = new Vector2(len, wid); }
            if (Math.Abs(ang - _aa[i]) > 0.1f) { _aa[i] = ang; rt.localRotation = Quaternion.Euler(0f, 0f, ang); }
            if (state != _ac[i]) { _ac[i] = state; _img[i]!.color = ColorOf(i, h, state); }
        }
    }

    private Color ColorOf(int i, int h, int state)
    {
        if (i == IPtIn) return new Color(1f, 1f, 1f, state == 2 ? 0.35f : 1f);
        if (h < 0) return new Color(1f, 1f, 1f, state == 2 ? 0.3f : 0.85f);   // the camera marker's facing dashes
        ColorRgba c = h switch { HX => AxisX, HY => AxisY, HZ => AxisZ, HRing => RingColor, _ => default };
        var u = h == HPoint ? _accent : new Color(c.R, c.G, c.B, 1f);
        if (state == 1) u = Color.Lerp(u, Color.white, 0.45f);
        else if (state == 2) u.a = 0.3f;
        return u;
    }
}
