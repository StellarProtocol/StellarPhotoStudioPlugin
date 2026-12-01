using System;
using System.Globalization;
using System.Text;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — LAYERED files per dancer (redesign 2026-12-01): each dancer = one Dance file (MpDancer.Motion) + up to 3
// layer files (MpDancer.Layers: a face / lip file or any .vmd, e.g. hands). The converter starts from the dance and each
// later layer REPLACES only the bone / morph tracks it contains (Vmd/VmdLayers.cs) — so the clip AND the face tracks the
// Face chip drives (MpClip.Face = VmdFace.Bake of the merged motion) come from the merge.
// Cache: the clip key appends the ordered layer list (path + mtime + size each; MpLayersKey) — "" without layers, so
// layer-free keys (and their cached clips) are unchanged. A layer change re-converts only THAT dancer's (dance + layers)
// set: while playing it switches in step without stopping (MotionStudio.HotSwap.cs), otherwise it goes back to idle until
// the next Play all; every other cached clip stays.
internal sealed partial class MotionStudio
{
    private const int MsMaxLayers = SongPlan.MaxLayers;   // 3

    /// <summary>Dancer card "Dance" combo: the file (null = Stand still). Only files of the dancer list (_mpFiles).</summary>
    private void MsSetDance(int slot, MpFile? f)
    {
        if (f == null) { MpPickMotion(slot, 0); return; }
        int i = _mpFiles.IndexOf(f);
        if (i >= 0) MpPickMotion(slot, i + 1);
    }

    /// <summary>Dancer card layer line `index` (0..2): replace it, remove it (f = null), or add one (index == count).
    /// A camera / music / unknown file is refused (false).</summary>
    private bool MsSetLayer(int slot, int index, MpFile? f)
    {
        var d = MpDancerAt(slot);
        if (d == null || index < 0) return false;
        if (f != null && (f.IsMusic || f.Kind == VmdKind.Camera || !_mpFiles.Contains(f))) return false;
        if (f == null)
        {
            if (index >= d.Layers.Count) return false;
            d.Layers.RemoveAt(index);
        }
        else if (index < d.Layers.Count)
        {
            if (d.Layers[index] == f) return true;
            d.Layers[index] = f;
        }
        else if (index == d.Layers.Count && d.Layers.Count < MsMaxLayers) d.Layers.Add(f);
        else return false;
        MsDancerFilesChanged(d);
        return true;
    }

    private void MsClearLayers(int slot)
    {
        var d = MpDancerAt(slot);
        if (d == null || d.Layers.Count == 0) return;
        d.Layers.Clear();
        MsDancerFilesChanged(d);
    }

    // Same rule as a dance pick (MpPickMotion): a running load is cancelled; while playing, a dancer on stage keeps dancing
    // and switches to its new set in step once converted (MotionStudio.HotSwap.cs); otherwise it goes back to idle and picks
    // its new set up at the next Play all.
    private void MsDancerFilesChanged(MpDancer d)
    {
        if (_mpState == MpState.Loading) MpCancel();
        _mpErr = "";
        if (d.Clip != null && !MsHotSwap(d)) { MpDancerLetGo(d, reset: true); MpAfterGroupChange(); }
        foreach (var l in d.Layers) if (l.Last == MpBad) MpFailBadFile(l);
        MpStatusDirty();
    }

    // Cold (Play all): the ordered layer set as a cache-key suffix; "" = no layers (keys unchanged).
    private static string MpLayersKey(MpDancer d)
    {
        if (d.Layers.Count == 0) return "";
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("|layers");
        foreach (var l in d.Layers)
            sb.Append(' ').Append(l.Path).Append('@').Append(l.Mtime.Ticks.ToString(inv)).Append('#').Append(l.Size.ToString(inv));
        return sb.ToString();
    }

    // After a re-list: each layer → the same file (by path) in the new listing; gone / no longer a dancer-list file → dropped.
    private void MpRemapLayers(MpDancer d)
    {
        for (int k = d.Layers.Count - 1; k >= 0; k--)
        {
            MpFile? keep = null;
            foreach (var f in _mpFiles)
                if (f.Path.Equals(d.Layers[k].Path, StringComparison.OrdinalIgnoreCase)) { keep = f; break; }
            if (keep == null) d.Layers.RemoveAt(k);
            else d.Layers[k] = keep;
        }
    }
}
