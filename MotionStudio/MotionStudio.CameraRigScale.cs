using System;
using System.Globalization;
using System.Text;

namespace Stellar.PhotoStudio;

// Motion Studio MMD camera — the rig's hip-parent WORLD scale in the auto camera scale (KB MMD-Camera.md "ROOT CAUSE").
// In game 11-19 (`mpcam aim` at Snow Halation frame 1728, 9 dancers, true-world path = FK alone): every dancer's Hip_J PARENT
// has a world scale of 0.819, and the clip's hip translation is expressed in that parent's frame — so the whole formation
// and every height come out ×0.819 vs the converter's model-space numbers. The aim fit read exactly that (scale 0.820, rot
// −0.2°, no mirror, residual 0.012 m, chest yaw Δ 0.0°). The camera mapping used only the converter scale (0.0889 = game leg
// / reference leg) and so placed the camera for dancers 1/0.819 too big: side shots framed the back of a head.
// Fix: auto = converter scale × the ANCHOR dancer's hip-parent world scale, read once per group (Play all / camera on)
// through the validated true-world path (MotionStudio.TrueWorld.cs). Mixed rigs (e.g. Clone players with another
// body type) can differ: the anchor's value is used (the stage IS the anchor's frame) and the spread is logged / shown.
// Unreadable → 1 (the old behaviour) + a log line; while the camera runs, a few spaced retries (a copy's rig may not be up
// at Play all). `mpcam scale <x>` still overrides everything. Cold only: one ECS open + a few FK chains per read.
internal sealed partial class MotionStudio
{
    private const int MpCamRigTries = 5;                 // retries while on (then stays at the fallback for this group)
    private const float MpCamRigRetrySec = 2f;

    private int _mpCamAnchorIdx = -1;                    // _mpDancers index of the anchor (-1 = your model, no dancer on stage)
    private double _mpCamRigScale = 1;                   // anchor's Hip_J parent world scale; 1 = not read / fallback
    private bool _mpCamRigRead;                          // read for _mpCamRigSerial (false = fallback 1)
    private int _mpCamRigSerial = -1;                    // group serial of the last attempt series
    private int _mpCamRigTries;
    private float _mpCamRigNextTry;
    private string _mpCamRigNote = "not read yet";       // status: source, spread, or why it fell back

    private double MpCamConvScale => _mpCamAutoScale > 0 ? _mpCamAutoScale : 0.08;
    private double MpCamAutoScale => MpCamConvScale * _mpCamRigScale;

    // "auto = 0.0889 × 0.819 = 0.0728" (status / scale / aim lines).
    private string MpCamAutoText() => string.Format(CultureInfo.InvariantCulture, "auto = {0:0.0000} × {1:0.000} = {2:0.0000}",
        MpCamConvScale, _mpCamRigScale, MpCamAutoScale);

    // Cold. Once per group: a success sticks; a failure leaves 1 and counts a try (MpCamRigScaleRetry spaces the rest).
    private void MpCamReadRigScale(string when)
    {
        if (_mpCamRigSerial != _mpGroupSerial) { _mpCamRigSerial = _mpGroupSerial; _mpCamRigRead = false; _mpCamRigTries = 0; }
        if (_mpCamRigRead) return;
        _mpCamRigTries++;
        _mpCamRigNextTry = MpNow + MpCamRigRetrySec;
        var inv = CultureInfo.InvariantCulture;
        try
        {
            if (MpCamRigScaleRead(out double anchor, out string spread, out string why))
            {
                _mpCamRigScale = anchor;
                _mpCamRigRead = true;
                _mpCamRigNote = $"anchor {MpCamAnchorName()} {anchor.ToString("0.000", inv)}{spread}";
                MsInfo($"[MpCam] rig scale ({when}): {MpCamAutoText()}  — anchor {MpCamAnchorName()} Hip_J parent world scale {anchor.ToString("0.000", inv)}{spread}");
                return;
            }
            MpCamRigFallback(when, why);
        }
        catch (Exception ex) { MpCamRigFallback(when, ApMsg(ex)); }
    }

    private void MpCamRigFallback(string when, string why)
    {
        _mpCamRigScale = 1;
        _mpCamRigNote = $"unread → 1 ({why})";
        _services.Log.Warning($"[MpCam] rig scale ({when}, try {_mpCamRigTries}/{MpCamRigTries}): {why} → falling back to 1 ({MpCamAutoText()})");
    }

    // 10 Hz while the camera is on (MpCamTick): spaced retries until read or out of tries. A field compare when settled.
    private void MpCamRigScaleRetry()
    {
        if (_mpCamRigRead && _mpCamRigSerial == _mpGroupSerial) return;
        if (_mpCamRigSerial == _mpGroupSerial && (_mpCamRigTries >= MpCamRigTries || MpNow < _mpCamRigNextTry)) return;
        MpCamReadRigScale("retry");
    }

    private string MpCamAnchorName() => _mpCamAnchorIdx < 0 ? "you" : MpRowName(_mpCamAnchorIdx);

    // The anchor's Hip_J parent world scale + every other on-stage dancer's (spread text only when they differ).
    private bool MpCamRigScaleRead(out double anchor, out string spread, out string why)
    {
        anchor = double.NaN; spread = ""; why = "";
        var x = MpEcsOpen(out var err);
        if (x == null) { why = "ECS access failed: " + err; return false; }
        MpCompleteFor(x, "Unity.Transforms.LocalToWorld");
        double min = double.MaxValue, max = double.MinValue;
        int n = 0;
        var each = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        if (_mpCamAnchorIdx < 0)
        {
            if (!MpCamRigScaleOf(x, null, out anchor, out why)) return false;
        }
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d?.Clip == null) continue;
            if (!MpCamRigScaleOf(x, d, out double sc, out string w))
            {
                if (i == _mpCamAnchorIdx) { why = $"anchor {MpRowName(i)}: {w}"; return false; }
                continue;
            }
            if (i == _mpCamAnchorIdx) anchor = sc;
            n++; min = Math.Min(min, sc); max = Math.Max(max, sc);
            each.Append(each.Length > 0 ? ", " : "").Append(MpRowName(i)).Append(' ').Append(sc.ToString("0.000", inv));
        }
        if (double.IsNaN(anchor)) { why = "anchor dancer not on stage"; return false; }
        if (n > 1) spread = max - min > 0.005
            ? string.Format(inv, "  ⚠ dancers DIFFER: {0:0.000}..{1:0.000} over {2} ({3}) — using the anchor's", min, max, n, each)
            : string.Format(inv, "  (all {0} dancers {1:0.000}..{2:0.000})", n, min, max);
        if (x.LastErr.Length > 0) spread += $"  [ECS soft error: {x.LastErr}]";
        return true;
    }

    // One dancer (null = your own model). Sane range only: a garbage read must never shrink the camera stage to nothing.
    private bool MpCamRigScaleOf(MpEcs x, MpDancer? d, out double sc, out string why)
    {
        sc = double.NaN;
        object? model = d == null || d.IsYou ? MpPlayerModel() : d.Model;
        uint uid = d?.Uid ?? 0;
        if (uid == 0 && model != null) { try { uid = ApModelOf(model).Uid; } catch { uid = 0; } }
        if (uid == 0) { why = "no ECS uid yet"; return false; }
        if (MpTwFor(x, uid, model, out why) is not { } t) return false;
        sc = MpTwParentScale(t, "Hip_J");
        if (double.IsNaN(sc) || sc < 0.2 || sc > 5) { why = $"Hip_J parent world scale {sc.ToString("0.000", CultureInfo.InvariantCulture)} out of range (path {t.How})"; return false; }
        return true;
    }
}
