using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — BLENDED MOUTH, the bake side (user-approved 2026-12-02; the per-frame play is MotionStudio.MouthPlay.cs,
// the math Vmd/MouthBake.cs). Route proven by the `mpmouth` probe (Face-Expression-Animation.md "Probe results"): the head is
// its own ECS model, its mouth = Override layer 6, and a clip we bake from Σ weight·(shape − base) renders the in-between
// mouth. One baked clip per (face track, mouth file "Open wider", mouth prefix, base prefix, shape-table version) — shared by every dancer with
// that face type and file; the Timing shift is NOT part of it (applied in the play time).
//
// Life of a bake (MpMouthBake.State):
//   0 loading — the used shape clips (mouth-region prefix) + the eye-base `…def` are held through the Face preload holds
//               (FacePreload.cs MpFaceHoldStart: LoadClip polled, never awaited, held for the session). A shape clip that
//               fails under the mouth prefix retries ONCE under the base prefix (the strongest-clip route's rule).
//   1 baking  — main thread snapshots the held blobs + the head rig (managed byte copies, header-gated), then a background
//               Task parses and bakes (pure managed math; nothing touches the game off the main thread).
//   2 ready   — the engine poll creates the blob on the main thread (ApClipCreateRef = BlobAssetReference.Create, the body
//               route), held in _apClips (so plugin dispose stops its layer and LEAKS it — never freed under a live ECS).
//   3 failed  — dancers using it fall back to the strongest-clip mouth (one log line each, MouthPlay.cs).
// Unused bakes (no dancer) stay cached for MpMouthIdleSec (Stop → Play reuses them), then are freed the deferred way
// (_apClipFree, 1.5 s after the last layer stopped — ECS-Animation-Rukhanka.md). Poll = the engine's 250 ms tick, only
// while any bake exists; idle = one Count read.
internal sealed partial class MotionStudio
{
    private const float MpMouthLoadMaxSec = 12f, MpMouthIdleSec = 60f;
    private const uint  MpMouthFlagsKeep = ~0x8u;   // root-motion flag off (the probe's blend flags; head has no root)

    private sealed class MpMouthBake
    {
        public VmdFaceTrack Track = null!;
        public int Pct;
        public string MouthPfx = "", BasePfx = "", Who = "";
        public int State;                                   // 0 loading · 1 baking · 2 ready · 3 failed
        public readonly Dictionary<string, string> Full = new(StringComparer.Ordinal);   // short → held name it loads as
        public readonly HashSet<string> Retried = new(StringComparer.Ordinal);
        public float Started, IdleSince;
        public uint RigUid;
        public Task<MouthBakeResult?>? Job;
        public ApClip? Clip;
        public int Frames, Users, Seq;
        public int Ver;                                     // MouthShapes.Version it was made under (`mpmouth ishape`)
        public (string Clip, double Coef)[][] Parts = null!;   // …and that table (a bake never sees a later swap)
        public string Why = "";
    }

    private readonly List<MpMouthBake> _mpMouthBakes = new();
    private int _mpMouthSeq;

    // The bake for these inputs (cached or started now). Cold: only when a dancer's wanted (track, pct, prefixes) changes.
    private MpMouthBake MpMouthGet(VmdFaceTrack tr, int pct, string mouthPfx, string basePfx, uint headUid, string who)
    {
        foreach (var b in _mpMouthBakes)
            if (ReferenceEquals(b.Track, tr) && b.Pct == pct && b.Ver == MouthShapes.Version && b.MouthPfx == mouthPfx && b.BasePfx == basePfx && b.State != 3) return b;
        var nb = new MpMouthBake { Track = tr, Pct = pct, MouthPfx = mouthPfx, BasePfx = basePfx, RigUid = headUid, Who = who,
                                   Started = MpNow, Seq = ++_mpMouthSeq, Ver = MouthShapes.Version, Parts = MouthShapes.Parts };
        _mpMouthBakes.Add(nb);
        var api = MpFaceHoldApi();
        if (api == null) { MpMouthFail(nb, "clip API unavailable"); return nb; }
        var used = MouthShapes.Used(tr);
        for (int s = 0; s < used.Length; s++)
            if (used[s]) foreach (var (clip, _) in nb.Parts[s]) nb.Full[clip] = mouthPfx + clip;
        nb.Full["def"] = basePfx + "def";
        foreach (var name in nb.Full.Values) MpFaceHoldStart(api, name, nb.Started);
        return nb;
    }

    private static void MpMouthFail(MpMouthBake b, string why) { b.State = 3; b.Why = why; }

    // Engine poll (250 ms), only while bakes exist: advance loads / jobs, run the dancers' 1 Hz head check, evict idle bakes.
    private void MpMouthPoll()
    {
        float now = MpNow;
        if (_mpFaceLoadsPending > 0) MpFacePreloadPoll(now);   // our holds also complete when no face is being applied
        for (int i = _mpMouthBakes.Count - 1; i >= 0; i--)
        {
            var b = _mpMouthBakes[i];
            try
            {
                if (b.State == 0) MpMouthLoadStep(b, now);
                else if (b.State == 1 && b.Job is { IsCompleted: true }) MpMouthJobDone(b);
            }
            catch (Exception ex) { MpMouthFail(b, "bake step threw " + ApMsg(ex)); }
            if (b.Users > 0 || b.State == 1) continue;
            if (b.State == 3 || now - b.IdleSince > MpMouthIdleSec) { _mpMouthBakes.RemoveAt(i); MpMouthFree(b); }
        }
        MpMouthWatch(now);   // MouthPlay.cs
    }

    // All holds settled? Missing mouth-prefix clips retry once under the base prefix; then snapshot + start the job.
    private void MpMouthLoadStep(MpMouthBake b, float now)
    {
        bool pending = false;
        var api = MpFaceHoldApi();
        foreach (var kv in new List<KeyValuePair<string, string>>(b.Full))   // cold: ≤ 13 names, 4 Hz while loading
        {
            if (!_mpFaceHolds.TryGetValue(kv.Value, out var h)) { pending = true; continue; }
            if (h.State == 0) { pending = true; continue; }
            if (h.State == 2 && kv.Key != "def" && b.MouthPfx != b.BasePfx && b.Retried.Add(kv.Key) && api != null)
            {
                b.Full[kv.Key] = b.BasePfx + kv.Key;
                MpFaceHoldStart(api, b.Full[kv.Key], now);
                pending = true;
            }
        }
        if (pending && now - b.Started < MpMouthLoadMaxSec) return;
        MpMouthStartJob(b);
    }

    // Main thread: managed copies of every held clip + the head rig, then the pure bake on a background Task.
    private void MpMouthStartJob(MpMouthBake b)
    {
        var bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        byte[]? def = null;
        foreach (var kv in b.Full)
        {
            var bb = MpFaceHoldBytes(kv.Value);
            if (bb == null) continue;
            if (kv.Key == "def") def = bb; else bytes[kv.Key] = bb;
        }
        if (bytes.Count == 0) { MpMouthFail(b, "no shape clip loaded (" + string.Join(" ", b.Full.Values) + ")"); return; }
        byte[]? rig = null;
        try { rig = b.RigUid != 0 ? ApRigBlobCopyUid(b.RigUid) : null; } catch { rig = null; }   // refPose fallback only
        uint flags = 0;
        foreach (var bb in bytes.Values) { flags = BitConverter.ToUInt32(bb, 0x38) & MpMouthFlagsKeep; break; }
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"mpmouth-bake|{b.Seq}|{b.Ver}|{b.Pct}|{b.MouthPfx}|{b.BasePfx}|{b.Track.Start}|{b.Track.Frames}"));
        var tr = b.Track;
        int pct = b.Pct;
        var parts = b.Parts;
        b.State = 1;
        b.Job = Task.Run(() => MpMouthBakeJob(tr, pct, parts, bytes, def, rig, flags, hash));
    }

    // Background thread: managed data only (no game calls, no logging).
    private static MouthBakeResult? MpMouthBakeJob(VmdFaceTrack tr, int pct, (string Clip, double Coef)[][] parts,
        Dictionary<string, byte[]> bytes, byte[]? def,
        byte[]? rigBytes, uint flags, byte[] hash)
    {
        var clips = new Dictionary<string, HeadClip>(StringComparer.Ordinal);
        foreach (var kv in bytes) clips[kv.Key] = HeadClip.Parse(kv.Value);
        Dictionary<string, RigBone>? rig = null;
        if (rigBytes != null)
        {
            try
            {
                var gr = GameRig.FromBlob(rigBytes, new Dictionary<string, string>());
                rig = new Dictionary<string, RigBone>(StringComparer.Ordinal);
                foreach (var rb in gr.Bones) rig[Convert.ToHexString(rb.Hash)] = rb;
            }
            catch { rig = null; }   // refPose is only the last fallback for a channel the def clip doesn't key
        }
        return MouthBake.Bake(new MouthBakeInput
        {
            Track = tr, Pct = pct, Parts = parts, Clips = clips, Def = def == null ? null : HeadClip.Parse(def), Rig = rig, Hash = hash, Flags = flags,
        });
    }

    private void MpMouthJobDone(MpMouthBake b)
    {
        var job = b.Job!;
        b.Job = null;
        if (job.IsFaulted) { MpMouthFail(b, "bake threw " + (job.Exception?.GetBaseException().Message ?? "?")); return; }
        var r = job.Result;
        if (r == null) { MpMouthFail(b, "nothing to bake (no shape clip keys a bone)"); return; }
        var clip = ApClipCreateRef(r.Blob, $"mouth:{b.Seq}", "baked mouth");
        if (clip == null) { MpMouthFail(b, "BlobAssetReference.Create failed"); return; }
        _apClips[clip.Name] = clip;   // held: plugin dispose leaks it rather than free it under a live layer
        b.Clip = clip;
        b.Frames = r.Frames;
        b.State = 2;
        var inv = CultureInfo.InvariantCulture;
        _services.Log.Info($"[MpMouth] baked {b.Who} open={b.Pct}% prefix={b.MouthPfx} frames={r.Frames} shapes={r.Shapes} bones={r.Bones} " +
                           $"curves={r.Curves} keys={r.Keys} bytes={r.Blob.Length} bake={r.Ms.ToString("0.0", inv)}ms " +
                           $"wait={(MpNow - b.Started).ToString("0.00", inv)}s{(r.Dropped.Length > 0 ? " dropped=" + r.Dropped : "")}");
    }

    // Deferred free of an unused bake (its layers were stopped by the dancers that used it).
    private void MpMouthFree(MpMouthBake b)
    {
        var c = b.Clip;
        b.Clip = null;
        if (c == null) return;
        _apClips.Remove(c.Name);
        var keys = new List<(uint, ushort)>();
        foreach (var kv in _apLayerClip) if (kv.Value == c.Name) keys.Add(kv.Key);
        foreach (var k in keys) { try { ApStopLayer(k.Item1, k.Item2, 0f); } catch { } }   // nobody should still play it
        _apClipFree.Add((_services.Framework.TimeNow + 1.5f, c));
    }

    // A dancer takes / drops a reference (MouthPlay.cs). Idle time starts when the last one lets go.
    private void MpMouthRef(MpMouthBake? b, int d)
    {
        if (b == null) return;
        b.Users = Math.Max(0, b.Users + d);
        if (b.Users == 0) b.IdleSince = MpNow;
    }
}
