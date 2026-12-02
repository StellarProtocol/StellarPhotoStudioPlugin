using System;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — BLENDED MOUTH, the per-frame play (bake: MotionStudio.MouthBake.cs). Replaces the strongest-vowel-clip mouth
// (Face.cs) for every dancer whose head is an ECSAnimHeadComp: the dancer's baked clip is scrubbed on its head ECS model's
// mouth layer the way the body is scrubbed (CopyDrive.cs, probe-proven on the head 12-02):
//   ECSModelResourceManager.PlayClip(headUid, 6, ptr, fade 0.05 on the first send of a clip / 0 after, normT, speed 0,
//   weight 1, mask -1, normEnd 1) — the CopyDrive compiled delegate (MpPlayFast), 0 B per frame.
// normT = the dancer's face time (shared clock + lead − the mouth file's Timing, exactly the strongest-clip route's sample
// time) over the track length, so Timing / pause / seek / loop need no re-bake. While the baked mouth plays, the old route
// sends NOTHING on the mouth layer (MpFaceApply skips layer 3 — manual Mouth 3 IS head ECS layer 6); eyes / brows unchanged.
// Before the first bake is ready (and after a part change, until that part's bake is ready) the old route drives the mouth;
// an "Open wider" change (or a dev `mpmouth ishape` shape swap) keeps the current baked clip playing until its re-bake is
// ready (same track → still valid).
// Head uid: ECSAnimHeadComp.controller_ → ECSAnimHeadController.ecsUID_ (raw, VirtualQuery-guarded reads; offsets by field
// name once), re-checked at 1 Hz from the engine poll; a changed uid (model reload) releases the face, which re-attaches
// on the next tick with the new head. Fallback to the strongest-clip mouth (one `[MpMouth] fallback <dancer>: <why>` line):
// no ECS head comp / uid, bake failed, PlayClip not bound, 3 PlayClip errors. Release (Stop, let-go, remove, logout, Face
// OFF, part without face — every MpFaceRelease): StopAnimatorLayer(headUid, 6, 0.1) before the face's PlayDefault.
internal sealed partial class MotionStudio
{
    private const ushort MpMouthLayer = 6;          // head ECS layer of the manual Mouth layer (MANUAL_LAYER_OFFSET 3 + 3)
    private const float  MpMouthFadeIn = 0.05f;     // first send of a clip (from the strongest-clip mouth / an older bake)
    private const float  MpMouthNormMax = 0.99999f; // never exactly 1: a looped flag would wrap the last frame to the first

    private sealed class MpMouth
    {
        public uint HeadUid;
        public MpMouthBake? Bake, Want;   // playing / being baked for new inputs (Open wider, a new part)
        public bool Off;                  // fell back: the strongest-clip route drives this dancer's mouth until re-attach
        public bool Sent, Played;         // a PlayClip went out for Bake / ever (→ stop the layer on release)
        public int Errs;
        public float WatchAt;
        public VmdFaceTrack? KeysTrack;   // the track HasMouth was checked on
        public bool HasMouth;             // it keys a mouth channel (else: nothing to bake, the layer is left to the game)
    }

    private static int _mpMouthUidOff = -1;
    private int _mpMouthSends;                      // [MpFace] window: baked-mouth PlayClips

    // Per dancer per face tick (MpFaceApply). frame = the absolute VMD frame the face samples. true = the baked mouth owns
    // layer 6 this tick → the caller sends nothing on the mouth layer. Hot path: field compares + one bound native call.
    private bool MpMouthFrame(MpFace f, VmdFaceTrack tr, double frame, int pct)
    {
        var m = f.Mouth;
        if (m == null)
        {
            if (f.MouthTried || !MouthShapes.AnyUsed(tr)) return false;   // a motion without mouth keys never attaches
            m = MpMouthAttach(f);
            if (m == null) return false;
        }
        if (m.Off) return false;
        if (!ReferenceEquals(m.KeysTrack, tr)) { m.KeysTrack = tr; m.HasMouth = MouthShapes.AnyUsed(tr); }
        if (!m.HasMouth) { MpMouthStopLayer(m); return false; }   // a part without mouth keys: our layer off (no-op when idle)
        var want = m.Want ?? m.Bake;
        if (want == null || !ReferenceEquals(want.Track, tr) || want.Pct != pct || want.Ver != MouthShapes.Version)
            MpMouthSetWant(f, m, tr, pct);   // cold: on change (Open wider / part / `mpmouth ishape` shape-table swap)
        if (m.Want is { } nw)
        {
            if (nw.State == 2)
            {
                MpMouthRef(m.Bake, -1);
                m.Bake = nw;
                m.Want = null;
                m.Sent = false;
                _apLayerClip[(m.HeadUid, MpMouthLayer)] = nw.Clip!.Name;   // engine dispose stops this layer (Engine.Clip.cs)
            }
            else if (nw.State == 3) { MpMouthFallback(f, "bake failed: " + nw.Why); return false; }
        }
        var b = m.Bake;
        if (b == null || b.State != 2 || b.Clip == null || !ReferenceEquals(b.Track, tr)) return false;   // old route meanwhile
        var fast = MpPlayFast();
        if (fast == null) { MpMouthFallback(f, "PlayClip not bound"); return false; }
        float norm = (float)Math.Clamp((frame - tr.Start) / (b.Frames - 1), 0.0, MpMouthNormMax);
        try
        {
            fast(m.HeadUid, MpMouthLayer, b.Clip.Ptr, m.Sent ? 0f : MpMouthFadeIn, norm, 0f, -1);
            m.Sent = m.Played = true;
            _mpMouthSends++;
        }
        catch (Exception ex)
        {
            if (++m.Errs >= 3) { MpMouthFallback(f, "3 PlayClip errors, last: " + ApMsg(ex)); return false; }
        }
        return true;
    }

    private void MpMouthSetWant(MpFace f, MpMouth m, VmdFaceTrack tr, int pct)
    {
        MpMouthRef(m.Want, -1);
        m.Want = MpMouthGet(tr, pct, f.LayerPrefix[3], f.Prefix, m.HeadUid, f.Who);
        MpMouthRef(m.Want, +1);
        if (ReferenceEquals(m.Want, m.Bake)) { MpMouthRef(m.Want, -1); m.Want = null; }   // back to what is playing
    }

    private MpMouth? MpMouthAttach(MpFace f)
    {
        f.MouthTried = true;
        if (f.HcPtr == IntPtr.Zero) { MpMouthLog(f, "head comp is not an ECSAnimHeadComp"); return null; }
        uint uid = MpMouthReadUid(f);
        if (uid == 0) { MpMouthLog(f, "head ECS uid not readable"); return null; }
        MsInfo($"[MpMouth] {f.Who}: blended mouth on head uid {uid} layer {MpMouthLayer} (mouth prefix {f.LayerPrefix[3]}, base {f.Prefix}def)");
        return f.Mouth = new MpMouth { HeadUid = uid, WatchAt = MpNow + 1f };
    }

    // ECSAnimHeadComp.controller_ → ECSAnimHeadController.ecsUID_ (probe: = the `ecsUID` getter = HeadGameObject.ECSUid).
    // Raw + VirtualQuery-guarded, zero allocation; 0 = unreadable.
    private static uint MpMouthReadUid(MpFace f)
    {
        if (_mpMouthUidOff < 0)
        {
            int off = MpFaceFieldOffset("Panda.ZGame.ECSAnimHeadController", "ecsUID_");
            _mpMouthUidOff = off > 0 ? off : 0x18;   // release_4.7 dump 252850
        }
        MpFaceResolveOffsets();
        long hp = (long)f.HcPtr;
        if (hp == 0 || !MpReadable(hp + _mpFaceCtrlOff, 8)) return 0;
        long cp = MpI64(hp + _mpFaceCtrlOff);
        if (cp == 0 || !MpReadable(cp + _mpMouthUidOff, 4)) return 0;
        return (uint)MpI32(cp + _mpMouthUidOff);
    }

    // Engine poll: 1 Hz per dancer — the head uid still the one we play on?
    private void MpMouthWatch(float now)
    {
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            if (_mpDancers[i] is not { Face: { Mouth: { Off: false } m } f } d || now < m.WatchAt) continue;
            m.WatchAt = now + 1f;
            uint uid = MpMouthReadUid(f);
            if (uid == m.HeadUid) continue;
            _services.Log.Info($"[MpMouth] {f.Who}: head uid {m.HeadUid} → {uid} (model reloaded) — face re-attaches");
            MpFaceRelease(d);
        }
    }

    // This dancer's mouth back to the strongest-clip route until its face re-attaches.
    private void MpMouthFallback(MpFace f, string why)
    {
        var m = f.Mouth;
        if (m == null || m.Off) return;
        m.Off = true;
        MpMouthStopLayer(m);
        MpFaceResend(f);   // the old route re-plays its mouth clip from scratch next tick
        MpMouthLog(f, why);
    }

    // From MpFaceRelease, before its PlayDefault.
    private void MpMouthRelease(MpFace f)
    {
        var m = f.Mouth;
        f.Mouth = null;
        if (m != null) MpMouthStopLayer(m);
    }

    private void MpMouthStopLayer(MpMouth m)
    {
        MpMouthRef(m.Bake, -1);
        MpMouthRef(m.Want, -1);
        m.Bake = m.Want = null;
        if (!m.Played) return;
        m.Played = m.Sent = false;
        try { ApStopLayer(m.HeadUid, MpMouthLayer, 0.1f); }
        catch (Exception ex) { _services.Log.Warning($"[MpMouth] StopAnimatorLayer failed: {ApMsg(ex)}"); }
    }

    private void MpMouthLog(MpFace f, string why) => _services.Log.Info($"[MpMouth] fallback {f.Who}: {why}");
}
