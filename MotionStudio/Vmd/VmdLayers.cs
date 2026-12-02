using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// LAYERED files per dancer (Motion Studio redesign 2026-12-01): one Dance file + up to 3 layer files (a face / lip file, or
// any .vmd — e.g. hands). Rule: start from the dance; each later layer REPLACES only the bone tracks and the face (morph)
// tracks it contains, matched by name (bone: the raw cp932 name bytes as stored, like the reader; morph: the same);
// later layers win. Everything else — the other bones, the other morphs, the show/IK records, camera / light / shadow —
// stays the dance's. The merged motion then goes through the normal converter, so the clip AND the baked face tracks
// (VmdFace.Bake) both come from the merge.
// PURE MANAGED (worker thread; unit-tested).
internal static class VmdLayers
{
    /// <summary>A new motion = dance with each layer's bone / morph tracks replacing the same-named ones. The inputs are
    /// not modified (tracks are shared by reference: nothing downstream mutates a VmdTrack).</summary>
    public static VmdMotionData Merge(VmdMotionData dance, IReadOnlyList<VmdMotionData> layers)
    {
        if (layers.Count == 0) return dance;
        var tracks = new List<VmdTrack>(dance.Tracks);
        var morphs = new List<VmdMorphKey>(dance.Morphs);
        var notes = new List<string>(dance.SectionNotes);
        for (int li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            var boneNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in layer.Tracks) boneNames.Add(Convert.ToHexString(t.RawName));
            if (boneNames.Count > 0)
            {
                // Replace in place (a replaced bone keeps the dance's track order), append the new ones in layer order.
                var byName = new Dictionary<string, VmdTrack>(StringComparer.Ordinal);
                foreach (var t in layer.Tracks) byName[Convert.ToHexString(t.RawName)] = t;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < tracks.Count; i++)
                {
                    var key = Convert.ToHexString(tracks[i].RawName);
                    if (byName.TryGetValue(key, out var rep)) { tracks[i] = rep; seen.Add(key); }
                }
                foreach (var t in layer.Tracks)
                    if (seen.Add(Convert.ToHexString(t.RawName))) tracks.Add(t);
            }
            if (layer.Morphs.Count > 0)
            {
                var morphNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var m in layer.Morphs) morphNames.Add(Convert.ToHexString(m.RawName ?? Array.Empty<byte>()));
                morphs.RemoveAll(m => morphNames.Contains(Convert.ToHexString(m.RawName ?? Array.Empty<byte>())));
                morphs.AddRange(layer.Morphs);
            }
            notes.Add($"layer {li + 1}: {boneNames.Count} bone track(s), {layer.Morphs.Count} face key(s) replace the dance's");
        }
        return new VmdMotionData
        {
            ModelName = dance.ModelName, Tracks = tracks, Morphs = morphs, Camera = dance.Camera, Light = dance.Light,
            Shadow = dance.Shadow, IkKeys = dance.IkKeys, SectionNotes = notes,
        };
    }
}
