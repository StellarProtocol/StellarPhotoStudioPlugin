using System;
using System.Collections.Generic;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio.Songs;

// "Use this song" — WHO gets WHICH file (Motion Studio redesign 2026-12-01). Pure planning over the song's files; the
// window side (MotionStudio.SongUse.cs) applies the plan to the stage (adds copies, sets files, switches camera/music on).
//   Saved setup (song.json "setup") → rebuilt by position; each FileRef resolved by name, else size + fingerprint;
//     an unresolved ref is reported in Missing (that dancer / pick is left empty).
//   Automatic → the dances in file order go to You, Copy 1, … (≤ maxDancers; the rest counted in DancesDropped);
//     exactly ONE face / lip file → layered on every dancer; several → one-to-one by best name match (longest common
//     substring, case-insensitive; best pairs first, ties → file order); a face whose best match scores 0 or whose dances
//     are taken is left in UnusedFaces; the song's first camera file and first music file are picked and switched on.
// PURE (unit-tested).
internal readonly record struct PlanFile(string Rel, string Name, long Size, string Sha1, VmdKind Kind);

internal sealed class PlanDancer
{
    public int Dance = -1;                    // index into the plan's files (-1 = stand still / missing)
    public List<int> Layers = new();          // ≤ MaxLayers, in order
}

internal sealed class SongPlan
{
    public const int MaxLayers = 3;
    public bool FromSetup;
    public List<PlanDancer> Dancers = new();  // by position: [0] = You, [1] = Copy 1, …
    public int Camera = -1, Music = -1;       // file index (-1 = none)
    public bool CameraOn, MusicOn;
    public List<int> UnusedFaces = new();
    public List<string> Missing = new();      // saved-setup file names that were not found
    public int DancesDropped;                 // dances beyond maxDancers (automatic)
    public int FaceFiles;                     // face / lip files in the song (automatic)

    /// <summary>Dancers that got a face / lip layer (automatic: the layers are face files).</summary>
    public int DancersWithLayer
    {
        get { int n = 0; foreach (var d in Dancers) if (d.Layers.Count > 0) n++; return n; }
    }
}

internal static class SongPlanner
{
    public static SongPlan Auto(IReadOnlyList<PlanFile> files, int maxDancers)
    {
        var plan = new SongPlan();
        var dances = new List<int>();
        var faces = new List<int>();
        for (int i = 0; i < files.Count; i++)
        {
            switch (files[i].Kind)
            {
                case VmdKind.Dance: dances.Add(i); break;
                case VmdKind.FaceLip: faces.Add(i); break;
                case VmdKind.Camera: if (plan.Camera < 0) plan.Camera = i; break;
                case VmdKind.Music: if (plan.Music < 0) plan.Music = i; break;
            }
        }
        plan.CameraOn = plan.Camera >= 0;
        plan.MusicOn = plan.Music >= 0;
        plan.FaceFiles = faces.Count;
        int n = Math.Min(dances.Count, Math.Max(0, maxDancers));
        plan.DancesDropped = dances.Count - n;
        for (int k = 0; k < n; k++) plan.Dancers.Add(new PlanDancer { Dance = dances[k] });
        if (faces.Count == 1) { foreach (var d in plan.Dancers) d.Layers.Add(faces[0]); return plan; }
        if (faces.Count == 0) return plan;

        // Several faces: all (face, dancer) pairs by score, best first; one face per dancer, one dancer per face.
        var pairs = new List<(int Score, int Face, int Dancer)>();
        for (int f = 0; f < faces.Count; f++)
            for (int d = 0; d < plan.Dancers.Count; d++)
            {
                int s = MatchScore(files[faces[f]].Name, files[plan.Dancers[d].Dance].Name);
                if (s > 0) pairs.Add((s, f, d));
            }
        pairs.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Face != b.Face ? a.Face.CompareTo(b.Face) : a.Dancer.CompareTo(b.Dancer));
        var faceUsed = new bool[faces.Count];
        var dancerUsed = new bool[plan.Dancers.Count];
        foreach (var (_, f, d) in pairs)
        {
            if (faceUsed[f] || dancerUsed[d]) continue;
            faceUsed[f] = dancerUsed[d] = true;
            plan.Dancers[d].Layers.Add(faces[f]);
        }
        for (int f = 0; f < faces.Count; f++) if (!faceUsed[f]) plan.UnusedFaces.Add(faces[f]);
        return plan;
    }

    public static SongPlan FromSetup(SongSetup setup, IReadOnlyList<PlanFile> files, int maxDancers)
    {
        var plan = new SongPlan { FromSetup = true };
        int n = Math.Min(setup.Dancers.Count, Math.Max(0, maxDancers));
        for (int k = 0; k < n; k++)
        {
            var src = setup.Dancers[k];
            var d = new PlanDancer();
            if (src.Dance != null) d.Dance = ResolveOrNote(src.Dance, files, plan);
            foreach (var l in src.Layers)
            {
                if (d.Layers.Count >= SongPlan.MaxLayers) break;
                int i = ResolveOrNote(l, files, plan);
                if (i >= 0) d.Layers.Add(i);
            }
            plan.Dancers.Add(d);
        }
        if (setup.Camera?.File != null) { plan.Camera = ResolveOrNote(setup.Camera.File, files, plan); plan.CameraOn = setup.Camera.On && plan.Camera >= 0; }
        if (setup.Music?.File != null) { plan.Music = ResolveOrNote(setup.Music.File, files, plan); plan.MusicOn = setup.Music.On && plan.Music >= 0; }
        return plan;
    }

    private static int ResolveOrNote(SongFileRef r, IReadOnlyList<PlanFile> files, SongPlan plan)
    {
        int i = Resolve(r, files);
        if (i < 0) plan.Missing.Add(r.Name);
        return i;
    }

    /// <summary>File index for a saved ref: by name (case-insensitive), else size + fingerprint; -1 = not in the song.</summary>
    public static int Resolve(SongFileRef r, IReadOnlyList<PlanFile> files)
    {
        for (int i = 0; i < files.Count; i++) if (files[i].Rel.Equals(r.Name, StringComparison.OrdinalIgnoreCase)) return i;
        if (r.Sha1.Length == 0) return -1;
        for (int i = 0; i < files.Count; i++)
            if (files[i].Size == r.Size && files[i].Sha1.Equals(r.Sha1, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Longest common substring length, case-insensitive (0 = nothing in common).</summary>
    public static int MatchScore(string a, string b)
    {
        a = a.ToLowerInvariant(); b = b.ToLowerInvariant();
        if (a.Length == 0 || b.Length == 0) return 0;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        int best = 0;
        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                cur[j] = a[i - 1] == b[j - 1] ? prev[j - 1] + 1 : 0;
                if (cur[j] > best) best = cur[j];
            }
            (prev, cur) = (cur, prev);
            Array.Clear(cur);
        }
        return best;
    }
}
