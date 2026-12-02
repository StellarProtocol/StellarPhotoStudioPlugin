using System;
using System.Globalization;
using System.Reflection;

namespace Stellar.PhotoStudio;

// Motion Studio — hand a CLONE PLAYER / MONSTER back to idle (user bug 2026-12-02: after Stop, the cloned players kept their
// dance while You stopped; photo copies of you were fine).
//
// Why: we play on body layer 0 and NEVER stop it (stopping layer 0 empties the base layer and the game never re-plays it,
// MotionStudio.Anim.cs header) — the hand-back relies on the game re-playing its own state OVER our clip. You / a photo
// copy (CloneModelForPhoto of your entity) have an entity-driven state (idle). A Clone player / monster is a bare model
// (ZModelManager.CloneModel / GenerateModel, no ZEntity, no state machine driving it): PlayCurrentState AND
// AnimCompBase.PlayBaseState(EIdle) (ff0a72e) both return "ok" and change NOTHING — verified live with `mpmouth stage`
// after Stop: You L0 src clip0 = the game idle, Qeno / Aonnml L0 src clip0 = `OURS mp2` / `OURS mp3`, still dancing.
//
// Fix (the same probe showed it): a freshly LANDED clone plays the game's idle clip on L0 (src clip0 = a game clip blob
// root — for a same-body clone the very pointer You idle on). So snapshot that pointer when the dancer lands (before we
// lay anything; again at its first lay if the landing read found nothing), and on Stop / let-go PlayClip it back on L0
// ourselves: PlayClip(uid, 0, ExternalBlobPtr{ptr = idle root}, fade, normT 0, speed 1, weight 1, mask −1, normEnd 1) —
// the body route's own call. The idle clip's flags carry 0x2 (looped, ECS-Animation-Rukhanka.md "flags bits"), so speed 1
// loops it like before; a non-looped one would hold its last frame (logged).
//
// The blob is the GAME's (its clip cache): never ReleaseClip / dispose it, and never record it in _apLayerClip (a later
// free of OUR clip must not stop it). Use-after-free guard: at landing we keep the blob header's Length + Hash; on Stop the
// pointer is replayed only if its header still passes the gate (ValidationPtr == root, readable, same Length + Hash,
// sane bone count / length). Else fall back to the held game BASE IDLE of the dancer's body (as_f_ / as_m_base_idle,
// .IdleBase.cs), else YOUR current L0 clip when the dancer's rig hash equals yours (same body = same idle, as the probe
// showed), else leave it and log why. PlayBaseState stays first (harmless; the game's own route).
// Take 3 (live 2026-12-02, Qeno kept dancing): (1) "ours" = only blobs WE CREATED (!FromLoad). The VMD loader HOLDS the
// game's own as_f_base_idle — the very shared cache blob a female clone idles on — so counting held clips as ours rejected
// Qeno's real idle ("already plays OUR clip") and the you-fallback ("you play OUR clip"). (2) At landing L0 often has no
// clip yet ("src state 0 has no clip") → the landing read is retried each 250 ms engine poll for ≤ 2 s (.IdleBase.cs).
// Take 4 (live 2026-12-02, Babel): a PHOTO COPY kept dancing too (L0 = OURS mp5 after "current ok") → the snapshot + replay
// now cover every non-You dancer, and every release is verified afterwards (MotionStudio.StopVerify.cs).
// Cold: landing / first lay / Stop — reflection Invoke + VirtualQuery'd raw reads are fine.
internal sealed partial class MotionStudio
{
    private const int MpEAnimBaseIdle = 1;   // EAnimBase.EIdle
    private const float MpIdleFade = 0.25f;  // the fade the game's own idle state shows on a landed clone (probe: fade=0.25)
    private MethodInfo? _mpPlayBaseMi;
    private object?[]? _mpIdleArgs;          // built once from the bound parameter types

    // Returns " · idle …" for the stop line. d = the dancer (its landing idle snapshot), model = its ZModel.
    private string MpPlayIdle(MpDancer d, object model)
    {
        string r;
        try
        {
            var ac = ApGet(model, "AnimComp");
            if (ac == null) r = " · base idle: ANIMCOMP NULL";
            else
            {
                if (_mpPlayBaseMi == null)
                {
                    _mpPlayBaseMi = ApFindMethod(ac.GetType(), "PlayBaseState", 6, ApInst, "EAnimBase");
                    if (_mpPlayBaseMi != null)
                    {
                        var ps = _mpPlayBaseMi.GetParameters();
                        _mpIdleArgs = new[]
                        {
                            Enum.ToObject(ApElem(ps[0].ParameterType), MpEAnimBaseIdle), (object)(-1f),
                            Activator.CreateInstance(ApElem(ps[2].ParameterType)), MpStopFade, false, -1d,
                        };
                    }
                }
                if (_mpPlayBaseMi == null) r = " · base idle: NOT FOUND";
                else { _mpPlayBaseMi.Invoke(ac, _mpIdleArgs); r = " · base idle sent"; }
            }
        }
        catch (Exception ex) { r = " · base idle FAILED " + ApMsg(ex); }
        // A dancer we never laid (landing clear, an un-laid Stop reset) is still on the game's idle: nothing to restore.
        if (!d.Laid) return r;
        return r + MpRestoreIdleClip(d);
    }

    // ── landing snapshot ──────────────────────────────────────────────────────────────────────────────────────────
    // when: log tag ("landed" / "first lay" / "landed, retry"). Every non-You dancer: clone player / monster (MpCloneInsert /
    // MpMonInsert) and, since take 4, photo copies (MpCheckReady — PlayCurrentState failed on one live too). Re-snapshots each call (a re-landed dancer takes its new clip); never takes one of OUR clips. A "landed" miss arms the
    // ≤ 2 s retry (.IdleBase.cs); quiet = a retry's misses aren't logged (only its hit, or the give-up line).
    // Returns true = taken.
    private bool MpIdleSnap(MpDancer d, string when, bool quiet = false)
    {
        if (d.IsYou) return false;
        d.IdleClip = 0;
        if (when == "landed") { MpBaseIdleEnsure(); MpIdleRetryArm(d); }   // base idles held for the Stop fallback
        if (d.Uid == 0) { if (!quiet) MpStageLog($"idle snap ({when}) {d.Label}: no uid yet"); return false; }
        long p, p1;
        try { p = MpL0Clip(d.Uid, out p1, out var why); if (p == 0) { if (!quiet) MpStageLog($"idle snap ({when}) {d.Label} uid={d.Uid}: {why}"); return false; } }
        catch (Exception ex) { if (!quiet) MpStageLog($"idle snap ({when}) {d.Label}: read threw {ApMsg(ex)}"); return false; }
        if (MpIsOurClip(p)) { MpStageLog($"idle snap ({when}) {d.Label} uid={d.Uid}: L0 already plays OUR clip 0x{p:X} — not taken"); d.IdleRetryUntil = 0; return false; }
        if (!MpIdleHeader(p, out int len, out ulong hash, out uint flags, out string bad))
        { if (!quiet) MpStageLog($"idle snap ({when}) {d.Label} uid={d.Uid}: clip0 0x{p:X} fails the blob gate ({bad})"); return false; }
        d.IdleClip = p; d.IdleLen = len; d.IdleHash = hash; d.IdleRetryUntil = 0;
        MpStageLog($"idle snap ({when}) {d.Label} uid={d.Uid}: L0 clip 0x{p:X} len={len} flags=0x{flags:X}" +
                   $"{((flags & 2) != 0 ? " looped" : " NOT looped")} (+8 = 0x{p1:X}{(p1 != 0 ? " — 2nd clip ptr? blend state, only clip0 kept" : "")})" +
                   $"{MpHeldTag(p)}");
        return true;
    }

    // ── Stop: replay the snapshot ─────────────────────────────────────────────────────────────────────────────────
    private string MpRestoreIdleClip(MpDancer d)
    {
        if (d.Uid == 0) return " · idle clip FAILED no uid";
        long p = 0;
        string src = "landing";
        if (d.IdleClip == 0) src = "no landing snapshot";
        else if (!MpIdleHeader(d.IdleClip, out int len, out ulong hash, out _, out string bad)) src = "landing clip gone (" + bad + ")";
        else if (len != d.IdleLen || hash != d.IdleHash) src = $"landing clip changed (len {len} vs {d.IdleLen}, hash differs={hash != d.IdleHash})";
        else p = d.IdleClip;
        if (p == 0)
        {
            // Fallback 1: the held game base idle of its body (as_f_ / as_m_base_idle, .IdleBase.cs). 2: your current L0.
            string why = src;
            p = MpBaseIdleClip(d, out var baseWhy);
            if (p != 0) src = why + " → " + baseWhy;
            else
            {
                p = MpYourIdleClip(d, out src);
                if (p == 0)
                {
                    MpStageLog($"idle restore {d.Label} uid={d.Uid}: {why}; base idle: {baseWhy}; your clip: {src} — left as is");
                    return " · idle clip FAILED " + why + "; base idle: " + baseWhy + "; " + src;
                }
                src = why + " → base idle: " + baseWhy + " → " + src;
            }
        }
        var api = ApClipApiGet();
        var ebp = api == null ? null : ApMakeEbp((IntPtr)p);
        if (api == null || ebp == null) return " · idle clip FAILED clip api / ExternalBlobPtr";
        try
        {
            // PlayClip(uid, layer 0, ptr, fade, normTime 0, speed 1, weight 1, mask −1, normEnd 1) — NOT via ApClipPlayOn:
            // the game's blob must never land in _apLayerClip (our clip frees stop the layers recorded there).
            api.PlayClip.Invoke(null, new object?[] { d.Uid, (ushort)0, ebp, MpIdleFade, 0f, 1f, 1f, -1, 1f });
        }
        catch (Exception ex) { return " · idle clip FAILED PlayClip " + ApMsg(ex); }
        _mpIdleSent = true;   // MpDancerLetGo's immediate verify won't re-send it (.StopVerify.cs)
        return $" · idle clip restored (ptr 0x{p:X}, {src})";
    }

    // Fallback: YOUR current L0 clip, only when the dancer's rig is yours (same body → same idle; the probe showed a
    // same-body clone landing on your exact pointer). 0 + why when not usable.
    private long MpYourIdleClip(MpDancer d, out string why)
    {
        try
        {
            uint me = ApPlayerEntity() == null ? 0 : ApResolveModel(clone: false)?.Uid ?? 0;
            if (me == 0) { why = "your model not found"; return 0; }
            var mine = ApRigBlobCopyUid(me);
            var its = ApRigBlobCopyUid(d.Uid);
            if (mine == null || its == null || mine.Length < 16 || its.Length < 16) { why = "rig not readable"; return 0; }
            if (Convert.ToHexString(mine, 0, 16) != Convert.ToHexString(its, 0, 16)) { why = "its rig is not yours"; return 0; }
            long p = MpL0Clip(me, out _, out var err);
            if (p == 0) { why = "your L0: " + err; return 0; }
            if (MpIsOurClip(p)) { why = "you play OUR clip right now"; return 0; }
            if (!MpIdleHeader(p, out _, out _, out _, out var bad)) { why = "your clip fails the blob gate (" + bad + ")"; return 0; }
            why = "your current L0 clip (same rig)";
            return p;
        }
        catch (Exception ex) { why = "threw " + ApMsg(ex); return 0; }
    }

    // L0 src state's first clip pointer (MsReadLayers, .LayerRead.cs; clip0 = a clip blob ROOT — verified by
    // the removed `mpmouth stage` probe matching our own clip roots, "OURS mpN"). p1 = the next qword (a 2nd clip of a blend state, if any).
    private long MpL0Clip(uint uid, out long p1, out string why)
    {
        p1 = 0;
        var rows = MsReadLayers(uid, out why);
        if (rows == null) return 0;
        foreach (var r in rows)
        {
            if (r.Layer != 0) continue;
            p1 = r.Src.Clip1;
            if (r.Src.Clip0 == 0) why = $"L0 src state {r.Src.Id} has no clip";
            return r.Src.Clip0;
        }
        why = "no layer 0 element";
        return 0;
    }

    // OURS = a blob WE CREATED (converter / bake / clipmod: !FromLoad). A FromLoad clip is the GAME's cached blob we merely
    // hold a LoadClip ref on (base idles, face / mouth shape clips) — the same pointer the game's own idle plays, so it
    // must never count as ours (take 3: the held as_f_base_idle made Qeno's real idle look like OUR clip).
    private bool MpIsOurClip(long p)
    {
        if (p == 0) return false;
        foreach (var kv in _apClips) if (!kv.Value.FromLoad && (long)kv.Value.Root == p) return true;
        foreach (var f in _apClipFree) if (!f.Clip.FromLoad && (long)f.Clip.Root == p) return true;
        return false;
    }

    // " (= held game clip <name>)" when p is a game clip we hold a LoadClip ref on — log readability only.
    private string MpHeldTag(long p)
    {
        if (p != 0) foreach (var kv in _apClips) if (kv.Value.FromLoad && (long)kv.Value.Root == p) return " (= held game clip " + kv.Key + ")";
        return "";
    }

    // BlobAssetHeader gate (Engine.ClipBlob.cs layout): 32 B before the root, ValidationPtr == root, sane Length; then the
    // AnimationClipBlob fields — bones BlobArray length @0x14, flags @0x38, length (s) @0x40 — must look like a clip.
    private static bool MpIdleHeader(long root, out int len, out ulong hash, out uint flags, out string bad)
    {
        len = 0; hash = 0; flags = 0;
        if (root == 0 || (root & 7) != 0 || !MpReadable(root - 32, 32 + 0x48)) { bad = "null / misaligned / unreadable"; return false; }
        if (MpI64(root - 32) != root) { bad = "ValidationPtr != root"; return false; }
        len = MpI32(root - 24);
        hash = (ulong)MpI64(root - 16);
        if (len < 0x48 || len > 64 << 20) { bad = "Length " + len.ToString(CultureInfo.InvariantCulture); return false; }
        int bones = MpI32(root + 0x14);
        flags = (uint)MpI32(root + 0x38);
        float secs = MpF32(root + 0x40);
        if (bones <= 0 || bones > 4096 || !(secs > 0f && secs < 3600f))
        { bad = $"bones {bones} length {secs.ToString("0.###", CultureInfo.InvariantCulture)} s"; return false; }
        bad = "";
        return true;
    }
}
