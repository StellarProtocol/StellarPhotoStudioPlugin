using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.PhotoStudio;

// Motion Studio — REGISTRY of every model we create (photo copies, monsters), so none can outlive the stage list unseen
// (bug hunt 2026-12-02, "the other players keep dancing after Stop").
// Stop / the dancer list can only reach a model through _mpDancers; a model made by an add whose answer was lost, a cancel
// racing a landing, or any future path that forgets to recycle would keep whatever we last laid on it and nothing could
// release it. The registry closes that hole:
//   • added where a model is born — ApClonePhotoModel, MpMonStart;
//   • dropped where it is recycled — ApRecyclePhotoModel / MpGhostRecycle (its uid is noted first);
//   • OWNED = a stage dancer's model, the monster job's model, the Anim Probe's `clone`. Anything else is an ORPHAN;
//   • Clone player models are NOT here: they belong to the framework's summon service (MotionStudio.Summon.cs), which
//     recycles them itself; a summon not on the stage is released through its handle (until PS 4cc57ed the plugin made
//     and registered them — helper + ECS clone + prefetched looks);
//   • MsOrphanSweep (Stop, Clear, a saved line-up rebuilt / cancelled, logout / dispose) releases each orphan to idle,
//     recycles it and logs one "[MpStage] orphan:" line — expected to stay silent; a line there is a bug to chase.
// All cold: adds / recycles / sweeps are user actions.
internal sealed partial class MotionStudio
{
    private const int MsMadePhoto = 0;   // RecyclePhotoModel; otherwise the MpGhost kinds (Lua 1 / ECS 2, MotionStudio.Ghost.cs)

    private sealed class MsMade
    {
        public object Model = null!;
        public IntPtr Ptr;
        public int Kind;
        public string What = "";
        public float Born;
        public uint Uid;                 // known once read (sweep / recycle); 0 = never loaded or unreadable
    }

    private readonly List<MsMade> _msMade = new();

    private void MsMadeAdd(object? model, int kind, string what)
    {
        if (model == null || MsMadeFind(model) != null) return;
        _msMade.Add(new MsMade { Model = model, Ptr = MpPtrOf(model), Kind = kind, What = what, Born = MpNow });
    }

    private MsMade? MsMadeFind(object model)
    {
        foreach (var m in _msMade) if (MsSame(model, m)) return m;
        return null;
    }

    // Same IL2CPP object: a Lua readback and a C# return can be different wrappers of one native model.
    private static bool MsSame(object? o, MsMade m) =>
        o != null && (ReferenceEquals(o, m.Model) || (m.Ptr != IntPtr.Zero && MpPtrOf(o) == m.Ptr));

    // Recycle helpers: BEFORE the recycle call (the uid is still readable) …
    private MsMade? MsMadeRecycling(object model)
    {
        var m = MsMadeFind(model);
        if (m != null && m.Uid == 0) m.Uid = MsUidOf(model);
        return m;
    }

    // … and once it returned.
    private void MsMadeGone(MsMade? m)
    {
        if (m != null) _msMade.Remove(m);
    }

    private static uint MsUidOf(object model)
    {
        try { return ApModelOf(model).Uid; } catch { return 0; }
    }

    // Who holds it (null = orphan).
    private string? MsMadeOwner(MsMade m)
    {
        for (int i = 1; i <= _mpCopyCount; i++)
        {
            if (_mpDancers[i] is not { } d) continue;
            if (MsSame(d.Model, m)) return MpSlotNames[i] + (d.Label != null ? " (" + d.Label + ")" : "");
        }
        if (_mpMon is { } mon && MsSame(mon.Model, m)) return "monster add / mpmon";
        if (MsSame(_apClone, m)) return "anim probe clone";
        return null;
    }

    // Release + recycle every orphan. Returns how many were found.
    private int MsOrphanSweep(string why)
    {
        List<MsMade>? orphans = null;
        foreach (var m in _msMade) if (MsMadeOwner(m) == null) (orphans ??= new()).Add(m);
        if (orphans == null) return 0;
        foreach (var m in orphans)
        {
            if (m.Uid == 0) m.Uid = MsUidOf(m.Model);
            string laid = MsLaidOn(m.Uid), rel = "no uid (never loaded)";
            if (m.Uid != 0)
            {
                // A stand-in dancer: MpRelease stops our non-zero layer, the reset idles it (MotionStudio.Anim.cs / .ReleaseIdle.cs).
                var tmp = new MpDancer { Model = m.Model, Uid = m.Uid, Ghost = m.Kind, Ready = true };
                try { rel = MpRelease(tmp, 0f, reset: true); } catch (Exception ex) { rel = "release failed " + ApMsg(ex); }
                ApClipForgetUid(m.Uid);
                MpClothForgetUid(m.Uid);
            }
            bool ok;
            try { ok = m.Kind == MsMadePhoto ? ApRecyclePhotoModel(m.Model) : MpGhostRecycle(m.Model, m.Kind); }
            catch (Exception ex) { ok = false; rel += "; recycle threw " + ApMsg(ex); }
            if (!ok) _msMade.Remove(m);   // manager gone / threw: drop it so the next sweep doesn't repeat the line
            MpStageLog($"orphan: {m.What} uid={m.Uid} made {(MpNow - m.Born).ToString("0.0", CultureInfo.InvariantCulture)} s ago, " +
                       $"NOT on the stage ({why}) — laid {laid} -> {rel}; recycled={ok}");
        }
        return orphans.Count;
    }

    // "L0=<clip> L6=<clip>" from our per-layer record, or "none". Cold.
    private string MsLaidOn(uint uid)
    {
        if (uid == 0) return "none";
        string s = "";
        foreach (var kv in _apLayerClip)
            if (kv.Key.Uid == uid) s += (s.Length > 0 ? " " : "") + "L" + kv.Key.Layer.ToString(CultureInfo.InvariantCulture) + "=" + kv.Value;
        return s.Length > 0 ? s : "none";
    }

    // Logout / dispose, after everything was recycled: the ECS world goes with the scene, nothing left to track.
    private void MsMadeReset()
    {
        MsOrphanSweep("logout / dispose");
        _msMade.Clear();
    }
}
