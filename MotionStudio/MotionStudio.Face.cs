using System;
using System.Diagnostics;
using System.Globalization;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio — FACE chip (approved 2026-11-18, motion-player-APPROVED.md "Addendum APPROVED — FACE chip"). Each dancer's
// mouth / eyes follow its motion's VMD face tracks (Vmd/VmdFace.cs bakes them at conversion) on the shared clock.
// Route = the Anim Probe's proven face calls (Face-Expression-Animation.md "In-game probe results"):
//   AnimHeadCompBase.PlayManualClip(<prefix><short>, layer, w, fade, -1, stay true) re-sent with a changing weight (fade: "No restarts")
//   (0.022 ms, 0 B per call); layer 3 = Mouth, 2 = Eye, 1 = EyeBrow (driven since 11-20). The clip names are face-type
//   prefixed per model: prefix = GetEyeBaseClipName() minus "def" (as_f_emo_f100-03_def → as_f_emo_f100-03_), or per
//   region from the model's EModelAnimHead{Eye,Brow,Mouth}Prefix attrs when readable (FacePrefix.cs). Auto-blink:
//   AnimBlinkComp.Enabled = false while we own the face (it would otherwise close the eyes over ours). Restore =
//   PlayDefault(-1, false) — ONE call for the whole head, every layer back to base (brows included: the controller
//   has a brow base state, browBaseState_) — + blink back to what it was — on Stop / let-go (walk away, pick, ✕) /
//   Remove / logout / dispose / Face OFF. A layer the motion keys nothing on is never sent (the game keeps it).
// MOUTH (12-02): the BLENDED mouth (MouthBake.cs / MouthPlay.cs — all mouth channels mixed into one baked head clip, い =
//   m_ha_05 + m_smile_01, Vmd/MouthShapes.cs) replaces this file's mouth layer whenever it is ready; the strongest-clip mouth below is the
//   interim (until the bake is ready) and the fallback (no ECS head comp, bake / play failure).
//
// Blend: the head controller has ONE manual state per layer (manualStates_[5]) — two clips on one layer can't blend.
// Disassembly (11-18, Face-Expression-Animation.md "Manual clip internals"): ECSAnimHeadComp.PlayManualClips with a
// layer != -1 is just PlayManualClip(names[0], layer, weights[0]) — every other entry is IGNORED; with layer -1 the list
// is indexed BY LAYER (0 Face … 4 Nose; an empty slot resets that layer to base). So "single" (DEFAULT since 11-18) =
// the strongest clip of the layer at its weight, one PlayManualClip. "multi" (kept for comparison: `mpface blend multi`)
// sends the active clips in clip-index order, i.e. it shows the LOWEST-index active clip — while あ fades out and い
// rises, the mouth stays on あ until it hits 0: the build-1a69ecd "mouth lags behind sometimes". A constant per-layer
// set would be worse (always names[0] = あ). Clip loading/lag: MotionStudio.FacePreload.cs.
//
// No restarts (single, 11-18 after 664e23c "still some delay"): playManualState with fade 0 does a full PlayClip EVERY call
// — the mouth clip restarted from its first (neutral) frame on every weight change, so it kept re-opening late. Same
// disassembly: same clip as the layer's current state AND fade > 0 → only SetAnimatorLayerData(weight). So per dancer per
// layer we track the clip we play: same strongest clip → weight-only send (fade MpFaceWeightFade > 0, no restart; also
// the keep-alive); a different clip → ONE play with fade MpFaceSwitchFade. If the game replaced our state under us, the
// weight-only send isn't "same clip" to the controller and it plays fully — so the keep-alive still repairs.
// LEAD: the face tracks are sampled at shared time + _mpFaceLead (default 0.10 s) so a vowel starts forming before its
// beat. Lead / fades are manual defaults, tunable with `mpface lead` / `mpface fade` (never persisted, never learned).
//
// Time: the SHARED clock, per dancer — MpFaceFrame = the dancer's own motion time (held at its last frame until the part
// ends, restarted by Loop with the group), the same time the body would get, but never the body's d.LastNorm (only set
// while a body clip is laid → -1 with Body OFF). Faces run with Body OFF on every dancer with a motion, You included.
//
// Perf (Plugin-Performance-Rules.md): sampled in the existing per-FRAME drive (CopyDrive.cs, 12-02) / the 10 Hz frozen re-pose —
// no own subscription. Per dancer: a 31-float sample into a shared buffer, the 28-clip mapping into a shared buffer, and a layer is
// sent only when one of its weights moved by > MpFaceEps — plus a keep-alive resend every MpFaceKeepSec of a held layer
// (the game's own head logic — idle/state changes, a body reset — can replace our clips; a pure "send on change" face
// then stays frozen on whatever the game left until the VMD next moves). Every call is a bound compiled delegate;
// prefixed clip names are built once per dancer at attach. [MpFace] every 10 s while playing.
internal sealed partial class MotionStudio
{
    private const string MpFaceCfgKey = "motionstudio_face";
    private const float  MpFaceEps = 0.004f;
    private const float  MpFaceKeepSec = 0.5f;   // held layer resent at 2 Hz (≈ 0.03 ms each)
    private const float  MpFaceLeadDef = 0.10f, MpFaceSwitchFadeDef = 0.07f, MpFaceWeightFadeDef = 0.05f;

    // ── the mapping (the ONE place) ───────────────────────────────────────────────────────────────────────────────
    // Game head clips (short names, prefixed per dancer + layer at attach) and the head layer each one plays on.
    // Short names: Face-Expression-Animation.md "Full head-clip inventory (S4)" (EmoClipsTable — every face type has the same set).
    private static readonly string[] MpFaceClips =
    {
        // Mouth (3)                                                                                     idx
        "m_open_03", "m_ha_02", "m_open_05", "m_open_06", "m_open_07", "m_smile_01",                  // 0-5
        "m_open_01", "m_ang_01", "m_neko_01", "m_ang_02", "m_smile_05",                               // 6-10
        // Eye (2)
        "e_close_01", "e_close_02", "e_close_01_l", "e_close_01_r", "e_close_02_l", "e_close_02_r",   // 11-16
        "e_close_03", "e_open_01", "e_sad_03", "e_ang_05", "e_sharp_03",                              // 17-21
        // EyeBrow (1)
        "b_ang_05", "b_sad_07", "b_up_02", "b_ang_03", "b_up_03", "b_ang_01",                         // 22-27
    };
    private static readonly int[] MpFaceClipLayer =
        { 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1 };
    private static readonly int[] MpFaceLayers = { 3, 2, 1 };   // Mouth, Eye, EyeBrow (EAnimHeadLayerBase)

    // (VMD channel → game clip × scale); a clip fed by several channels takes the MAX (blink + なごみ close the same eyes,
    // ∧ + 口角下げ the same mouth — a sum would over-drive). Why these values:
    //   あいうえお → m_open_03 / m_ha_02 / m_open_05 / m_open_06 / m_open_07. Started from the game's lip table
    //                 (LipAnimationTable row 0 "默认口型" = m_open_03/04/05/06/08), but an in-game contact sheet of the clips
    //                 (user-approved 11-18) showed m_open_04 renders an almost-closed line (い) and m_open_08 a tiny dot (お)
    //                 → い = m_ha_02, お = m_open_07.
    //   笑い (smile) → m_smile_01 (mouth) ×1 and e_close_02 (eye smile) ×1 — 笑い is mostly an eye morph in MMD, and at 1 it
    //                 is fully shut happy eyes (^^), as is the game's e_close_02 at 1. Was ×0.7 (11-18) so smiling eyes
    //                 wouldn't read as "closed", but a full 笑い then rendered half-shut (Bibideba f1430, user 12-04: "the
    //                 eye should be closed") → ×1 since 2.1.1.
    //   まばたき → e_close_01 ×1. Everything below = the MMD standard set mapped 11-20 (user: "you choose, I'll report
    //                 problems"), all ×1, picked from the S4 clip inventory + FacialLibraryTable meanings:
    //   eyes  ウィンク/ウィンク右 → e_close_01_l/_r (one-sided: replaces the old "e_close_01 ×0.5 both eyes" squint),
    //         ウィンク２(右) → e_close_02_l/_r (smiling wink), はぅ → e_close_03 (squeezed shut), なごみ → e_close_01,
    //         びっくり → e_open_01 (startled), じと目 → e_sad_03, キリッ → e_ang_05, 慈愛 → e_sharp_03 (gentle smile).
    //   brows 真面目 → b_ang_05, 困る → b_sad_07 (table: "troubled"), にこり → b_up_02 (smile), 怒り → b_ang_03 (angry),
    //         上 → b_up_03 (raised), 下 → b_ang_01 (lowered).
    //   mouth ▲ → m_open_01, ∧ → m_ang_01, ω → m_neko_01, はんっ → m_ha_02, えー → m_ang_02, にやり → m_smile_05 (smug),
    //         口角上げ → m_smile_01, 口角下げ → m_ang_01.
    // Sung vowels win the mouth (11-30): in MMD the expression mouth morphs (笑い ▲ ∧ ω えー にやり 口角上げ/下げ) are ADDITIVE
    // with あいうえお, but the head plays ONE clip per layer, so a held one replaced the singing (AiScream: a 口角上げ key held
    // at 1 all song → that dancer never lip-synced). So while a vowel is ≥ MpFaceVowelGate, and for MpFaceVowelHoldSec
    // after (gaps between syllables), the expression mouth clips are zeroed; they show only when the dancer isn't
    // singing. Eye/brow layers are untouched (笑い's eye smile still plays). Fixed constants, never tuned at runtime.
    private const int   MpFaceVowelLast = 4;             // mouth clips 0..4 = あいうえお; the other layer-3 clips are expressions
    private const float MpFaceVowelGate = 0.05f, MpFaceVowelHoldSec = 0.25f;
    private static readonly (int Ch, int Clip, float Scale)[] MpFaceMap =
    {
        (VmdFace.A, 0, 1f), (VmdFace.I, 1, 1f), (VmdFace.U, 2, 1f), (VmdFace.E, 3, 1f), (VmdFace.O, 4, 1f),
        (VmdFace.Smile, 5, 1f), (VmdFace.Smile, 12, 1f),
        (VmdFace.Tri, 6, 1f), (VmdFace.Wedge, 7, 1f), (VmdFace.Omega, 8, 1f), (VmdFace.Han, 1, 1f), (VmdFace.Ee, 9, 1f),
        (VmdFace.Niyari, 10, 1f), (VmdFace.CornerUp, 5, 1f), (VmdFace.CornerDown, 7, 1f),
        (VmdFace.Blink, 11, 1f), (VmdFace.Nagomi, 11, 1f),
        (VmdFace.Wink, 13, 1f), (VmdFace.WinkR, 14, 1f), (VmdFace.Wink2, 15, 1f), (VmdFace.Wink2R, 16, 1f),
        (VmdFace.Hau, 17, 1f), (VmdFace.Bikkuri, 18, 1f), (VmdFace.Jito, 19, 1f), (VmdFace.Kiri, 20, 1f), (VmdFace.Jiai, 21, 1f),
        (VmdFace.Majime, 22, 1f), (VmdFace.Komaru, 23, 1f), (VmdFace.Nikori, 24, 1f), (VmdFace.Ikari, 25, 1f),
        (VmdFace.BrowUp, 26, 1f), (VmdFace.BrowDown, 27, 1f),
    };

    // Per-dancer face state (null on the dancer = not attached). Per-layer arrays are indexed by MpFaceLayers slot.
    private sealed class MpFace
    {
        public object Hc = null!;                 // AnimHeadCompBase (declared wrapper; calls dispatch virtually)
        public string Prefix = "";                // from the eye base clip — the fallback for every layer
        public readonly string[] LayerPrefix = new string[5];   // per EAnimHeadLayerBase (attr 1131-1133 or Prefix)
        public string[] Full = Array.Empty<string>();   // prefixed clip names, parallel to MpFaceClips
        public readonly bool[] Use = new bool[MpFaceClips.Length];       // keyed by this dancer's track and not missing
        public readonly bool[] Missing = new bool[MpFaceClips.Length];   // failed to load/play → channel skipped
        public readonly bool[] Retried = new bool[MpFaceClips.Length];   // region prefix failed → retried with Prefix
        public VmdFaceTrack? Track;               // the track Use was built from (a new part's track → rebuilt)
        public object? Blink;                     // AnimBlinkComp
        public bool BlinkWas, BlinkOff;           // its Enabled before we turned it off / whether we did
        public readonly float[] Last = MpFaceNewLast();
        public readonly object?[] Names = new object?[3], Weights = new object?[3];   // multi: ZLists per MpFaceLayers slot
        public readonly int[] Mask = { -1, -1, -1 };    // multi: clip bits currently in Names[slot] (-1 = unknown → rebuild)
        public readonly float[] KeepAt = new float[3];   // per layer slot: resend a held layer from this time on
        public readonly int[] Playing = { -1, -1, -1 };  // single: clip index we last played per layer slot (-1 = none/unknown)
        public float VowelAt = float.NegativeInfinity;   // last tick a sung vowel was ≥ MpFaceVowelGate (never → no hold)
        public IntPtr HcPtr;                     // native ECSAnimHeadComp (pending diagnostic; Zero = other comp type)
        public string Who = "";
        public long PreT0;                        // preload start (Stopwatch ticks)
        public bool PreDone;                      // [MpFace] preload line written
        public MpMouth? Mouth;                    // blended (baked) mouth on head layer 6 (MouthPlay.cs); null = not (yet) attached
        public bool MouthTried;                   // its attach ran (a failure = the strongest-clip mouth for this attach)
    }

    // Force every layer out on the next apply (head state may have been reset under us).
    private static void MpFaceResend(MpFace f)
    {
        Array.Fill(f.Last, -1f);
        Array.Clear(f.KeepAt);
        Array.Fill(f.Playing, -1);   // next send per layer = a switch (full play)
    }

    // Absolute VMD frame for this dancer at shared absolute time absSec: its own motion time, clamped to [0, Length]
    // (a shorter motion holds its last face until the part ends). Independent of the body (Laid / LastNorm).
    private static double MpFaceFrame(MpClip c, float absSec) =>
        c.Start + Math.Clamp(absSec - c.Start / c.Fps, 0f, MathF.Max(c.Length, 0f)) * (double)c.Fps;   // the clip's own rate

    private static float[] MpFaceNewLast()
    {
        var a = new float[MpFaceClips.Length];
        Array.Fill(a, -1f);
        return a;
    }

    private bool _mpFaceOn = true;               // Face chip (persisted)
    private bool _mpFaceMulti;                   // mpface blend multi|single (default single — see header)
    private bool _mpFaceMultiBroken;             // multi threw / didn't bind → single for good
    private readonly float[] _mpFaceCh = new float[VmdFace.Count];
    private readonly float[] _mpFaceW = new float[MpFaceClips.Length];
    private float _mpFaceLead = MpFaceLeadDef;                 // mpface lead <s> (0..0.4)
    private float _mpFaceSwitchFade = MpFaceSwitchFadeDef;     // mpface fade <switch> <weight>
    private float _mpFaceWeightFade = MpFaceWeightFadeDef;     // must stay > 0: fade 0 = full replay (restart)

    // [MpFace] accumulators (10 s window)
    private int _mpFaceCalls, _mpFaceSkips, _mpFaceErrs, _mpFaceDancers, _mpFaceSwitches, _mpFaceWeightOnly;
    private long _mpFaceTicks, _mpFaceMaxTicks, _mpFaceWinStart;

    private void InitMpFace() => _mpFaceOn = _cfg.Get<bool>(MpFaceCfgKey, true);

    private void MpToggleFace()
    {
        if (_mpFaceOn && !_mpBodyOn) return;   // Body and Face can't both be off (.Body.cs)
        _mpFaceOn = !_mpFaceOn;
        _cfg.Set<bool>(MpFaceCfgKey, _mpFaceOn);
        _cfg.Save();
        if (!_mpFaceOn) MpFaceReleaseAll();   // normal face right away; ON re-attaches on the next drive tick / re-pose
    }

    private void MpFaceReleaseAll()
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { } d) MpFaceRelease(d);
    }

    // ── per tick (drive / frozen re-pose) ─────────────────────────────────────────────────────────────────────────
    // absSec = absolute VMD time of the shared clock (the same one the body pose uses).
    private void MpFaceApply(MpDancer d, int slot, float absSec)
    {
        if (!_mpFaceOn || d.Clip is not { Face: { } tr } mc) return;
        var f = d.Face;
        if (f == null)
        {
            if (d.FaceTried) return;   // attach failed this group: don't retry every tick
            f = MpFaceAttach(d, slot);
            if (f == null) return;
        }
        _mpFaceDancers++;
        if (!ReferenceEquals(f.Track, tr)) MpFaceSetTrack(f, tr);   // a new part's track (cold: once per part change)
        if (_mpFaceLoadsPending > 0 || !f.PreDone) MpFacePreloadPoll(MpNow);   // ≤ 10 Hz inside; idle = two reads
        var mouth = MsMouthSource(d);   // Motion fixes MOUTH: the file whose mouth keys this dancer shows (.MouthPanel.cs)
        int mouthPct = mouth?.MouthPct ?? MouthCurve.MinPercent;
        float mouthLag = (mouth?.MouthShift ?? 0) / 30f;   // + = later: sample earlier in the motion
        double frame = MpFaceFrame(mc, absSec + _mpFaceLead - mouthLag);   // lead: vowels form ahead of the beat
        tr.Sample(frame, _mpFaceCh);
        bool baked = MpMouthFrame(f, tr, frame, mouthPct);   // blended mouth on head layer 6 (MouthPlay.cs) → layer 3 not sent below
        float now = MpNow;
        var w = _mpFaceW;
        Array.Clear(w);
        foreach (var (ch, clip, scale) in MpFaceMap)
        {
            float v = _mpFaceCh[ch] * scale;
            if (v > w[clip]) w[clip] = v;
        }
        if (mouthPct != MouthCurve.MinPercent)   // "Open wider": the sung vowels only (expressions / blinks untouched)
            for (int c = 0; c <= MpFaceVowelLast; c++) w[c] = MouthCurve.Open(w[c], mouthPct);
        // Sung vowel wins the mouth (mapping header): edits w before the per-layer send, so single + multi both get it.
        float vMax = 0f;
        for (int c = 0; c <= MpFaceVowelLast; c++) if (w[c] > vMax) vMax = w[c];
        if (vMax >= MpFaceVowelGate) f.VowelAt = now;
        if (now - f.VowelAt < MpFaceVowelHoldSec)
            for (int c = MpFaceVowelLast + 1; c < w.Length; c++) if (MpFaceClipLayer[c] == 3) w[c] = 0f;
        for (int li = 0; li < MpFaceLayers.Length; li++)
        {
            int layer = MpFaceLayers[li];
            if (baked && layer == 3) continue;   // the baked mouth owns it (manual Mouth 3 = head ECS layer 6)
            bool moved = false, any = false;
            for (int c = 0; c < w.Length; c++)
            {
                if (MpFaceClipLayer[c] != layer || !f.Use[c]) continue;   // unkeyed / missing clips never drive a layer
                any = true;
                if (MathF.Abs(w[c] - f.Last[c]) > MpFaceEps) { moved = true; break; }
            }
            if (!any) continue;   // this motion keys nothing on the layer (e.g. no brow morphs) → the game keeps it
            if (!moved && now < f.KeepAt[li]) { _mpFaceSkips++; continue; }
            long t0 = Stopwatch.GetTimestamp();
            bool ok = _mpFaceMulti && !_mpFaceMultiBroken ? MpFaceSendMulti(f, li, layer, w) : MpFaceSendSingle(f, li, layer, w);
            long dtk = Stopwatch.GetTimestamp() - t0;
            _mpFaceCalls++;
            if (MpFaceLayerPending(f, layer)) _mpFacePendSends++;   // this send's clip load is still in flight
            _mpFaceTicks += dtk;
            if (dtk > _mpFaceMaxTicks) _mpFaceMaxTicks = dtk;
            if (!ok) continue;
            f.KeepAt[li] = now + MpFaceKeepSec;
            for (int c = 0; c < w.Length; c++) if (MpFaceClipLayer[c] == layer) f.Last[c] = w[c];
        }
    }

    // The strongest clip of the layer at its weight (all zero → the first clip at 0 = neutral). The playing clip wins
    // ties (e.g. everything at 0 after あ fades out: stay on あ at 0 — a weight-only send — instead of switching clips).
    // Same clip → weight-only (fade > 0, no restart); new clip → one play with the switch fade (header "No restarts").
    private bool MpFaceSendSingle(MpFace f, int li, int layer, float[] w)
    {
        int best = -1;
        for (int c = 0; c < w.Length; c++)
            if (MpFaceClipLayer[c] == layer && f.Use[c] && (best < 0 || w[c] > w[best])) best = c;
        if (best < 0) return false;
        int playing = f.Playing[li];
        if (playing >= 0 && f.Use[playing] && w[playing] >= w[best]) best = playing;
        bool same = best == playing;
        try
        {
            _mpFacePlay!(f.Hc, f.Full[best], layer, w[best], same ? _mpFaceWeightFade : _mpFaceSwitchFade, -1f, true);
            f.Playing[li] = best;
            if (same) _mpFaceWeightOnly++; else _mpFaceSwitches++;
            return true;
        }
        catch (Exception ex)
        {
            _mpFaceErrs++;
            MpFaceClipMissing(f, best, $"PlayManualClip threw {ApMsg(ex)}");   // logged once per (dancer, clip); skipped after
            return false;
        }
    }

    // ── attach / release ──────────────────────────────────────────────────────────────────────────────────────────
    private MpFace? MpFaceAttach(MpDancer d, int slot)
    {
        d.FaceTried = true;
        string who = slot >= 0 && slot < MpSlotNames.Length ? MpSlotNames[slot] : "?";
        try
        {
            var model = d.IsYou ? (ApPlayerEntity() == null ? null : ApResolveModel(clone: false)?.Model) : d.Model;
            if (model == null) { ApLine($"[MpFace] {who}: failed (no model)"); return null; }
            var hc = ApFaceHeadComp(model);
            if (hc == null) { ApLine($"[MpFace] {who}: failed (AnimHeadComp null)"); return null; }
            var baseName = ApCall(hc, "GetEyeBaseClipName")?.ToString() ?? "";
            if (!baseName.EndsWith("def", StringComparison.Ordinal) || baseName.Length <= 3)
            { ApLine($"[MpFace] {who}: failed (eye base clip '{baseName}' has no _def suffix)"); return null; }
            if (!MpFaceBindPlay(hc)) { ApLine($"[MpFace] {who}: failed (PlayManualClip not bound)"); return null; }
            // Multi bound HERE (cold, once per head-comp type), never inside the timed send: its 7 Expression.Compile cost
            // ~5 ms and, timed in the first call, made the [MpFace] window read avg 1.3 ms / max 5.1 ms.
            if (_mpFaceMulti && !_mpFaceMultiBroken && !MpFaceBindMulti(hc)) MpFaceMultiFail("bind failed");
            var f = new MpFace { Hc = hc, Prefix = baseName.Substring(0, baseName.Length - 3), Who = who };
            string pfx = MpFaceResolvePrefixes(f, model);   // per-region prefixes (FacePrefix.cs) — cold, once per attach
            f.Full = new string[MpFaceClips.Length];
            for (int c = 0; c < f.Full.Length; c++) f.Full[c] = f.LayerPrefix[MpFaceClipLayer[c]] + MpFaceClips[c];
            try
            {
                f.Blink = ApFaceBlink(model);
                if (f.Blink != null)
                {
                    f.BlinkWas = ApGet(f.Blink, "Enabled") is bool b && b;
                    if (f.BlinkWas) f.BlinkOff = MpFaceSetProp(f.Blink, "Enabled", false);
                }
            }
            catch (Exception ex) { ApLine($"[MpFace] {who}: blink off failed {ApMsg(ex)} (face still driven)"); }
            // Runtime type, not the wrapper's: AnimHeadComp comes back as the declared AnimHeadCompBase wrapper
            // (AnimProbe.Reflection.cs header), so GetType().Name never said "ECSAnimHeadComp" and pending wasn't sampled.
            if (ApRtType(hc) == "Panda.ZGame.ECSAnimHeadComp")
            {
                bool first = _mpFaceCtrlOff < 0;
                MpFaceResolveOffsets();   // pending diagnostic's raw offsets, by field name once (FacePreload.cs)
                if (first) ApLine($"[MpFace] pending offsets {_mpFaceOffSrc}");
                f.HcPtr = MpPtrOf(hc);
            }
            d.Face = f;
            MpFaceSetTrack(f, d.Clip!.Face!);   // which clips this motion keys → Use + preload of only those (FacePreload.cs)
            ApLine($"[MpFace] {who}: ok prefix={pfx} blink={(f.Blink == null ? "none" : f.BlinkOff ? "paused" : "was off")} " +
                       $"tracks={d.Clip?.Face?.Summary() ?? "none"} blend={(_mpFaceMulti && !_mpFaceMultiBroken ? "multi" : "single")}");
            return f;
        }
        catch (Exception ex) { ApLine($"[MpFace] {who}: failed {ApMsg(ex)}"); return null; }
    }

    // Normal game face back: PlayDefault + blink as it was. Safe to call on a dancer with no face.
    private void MpFaceRelease(MpDancer d)
    {
        d.FaceTried = false;
        var f = d.Face;
        if (f == null) return;
        d.Face = null;
        MpMouthRelease(f);   // baked mouth: its layer stopped first (MouthPlay.cs)
        try { ApCall(f.Hc, "PlayDefault", -1f, false); }
        catch (Exception ex) { _services.Log.Warning($"[MpFace] PlayDefault failed: {ApMsg(ex)}"); }
        if (f.BlinkOff && f.Blink != null)
        {
            try { MpFaceSetProp(f.Blink, "Enabled", true); }
            catch (Exception ex) { _services.Log.Warning($"[MpFace] blink restore failed: {ApMsg(ex)}"); }
        }
    }

    // Property set walking the declared chain (IL2CPP fields are properties; Enabled's setter is internal). Cold.
    private static bool MpFaceSetProp(object o, string name, object value)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var p = t.GetProperty(name, ApInst);
            var set = p?.GetSetMethod(nonPublic: true);
            if (set == null) continue;
            set.Invoke(o, new[] { value });
            return true;
        }
        return false;
    }

    // ── report (cold: every 10 s while driving + on stop) ─────────────────────────────────────────────────────────
    private void MpFaceMaybeReport()
    {
        if (Stopwatch.GetTimestamp() - _mpFaceWinStart >= 10 * Stopwatch.Frequency) MpFaceReport(final: false);
    }

    private void MpFaceReport(bool final)
    {
        long now = Stopwatch.GetTimestamp();
        double sec = (now - _mpFaceWinStart) / (double)Stopwatch.Frequency;
        if (MsDiag && _mpFaceWinStart != 0 && _mpFaceCalls + _mpFaceSkips > 0)   // built only with diagnostics on
        {
            double ms = 1000.0 / Stopwatch.Frequency;
            var inv = CultureInfo.InvariantCulture;
            MsInfo(
                $"[MpFace] {(final ? "stop " : "")}{sec.ToString("0.0", inv)}s blend={(_mpFaceMulti && !_mpFaceMultiBroken ? "multi" : "single")} " +
                $"dancer-ticks={_mpFaceDancers} calls={_mpFaceCalls} ({(sec > 0 ? _mpFaceCalls / sec : 0).ToString("0.0", inv)}/s) " +
                $"skips={_mpFaceSkips} switches={_mpFaceSwitches} weight-only={_mpFaceWeightOnly} pending={_mpFacePendSends} errs={_mpFaceErrs} mouth-baked={_mpMouthSends} avg={(_mpFaceCalls > 0 ? _mpFaceTicks * ms / _mpFaceCalls : 0).ToString("0.000", inv)}ms " +
                $"max={(_mpFaceMaxTicks * ms).ToString("0.000", inv)}ms total={(_mpFaceTicks * ms).ToString("0.0", inv)}ms");
        }
        _mpFaceCalls = _mpFaceSkips = _mpFaceDancers = _mpFacePendSends = _mpFaceSwitches = _mpFaceWeightOnly = _mpMouthSends = 0;
        _mpFaceTicks = _mpFaceMaxTicks = 0;
        _mpFaceWinStart = now;
    }
}
