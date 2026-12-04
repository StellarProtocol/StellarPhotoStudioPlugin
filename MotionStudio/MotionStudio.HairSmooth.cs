using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — HAIR / CLOTH SMOOTHING while dancers play. Why: the game's ECS DynamicboneSystem (dump.cs release_4.7
// 1439098) steps each hair / cloth chain at its own FIXED m_UpdateRate with an accumulator and no output interpolation. Hair
// chains (and most body chains) are baked at 30 Hz, so at ~90 fps the hair moves on 1 frame in 3 while the body we drive
// moves every frame → hair jitters against the body in fast dances (seen in game 12-04: loops 0,0,1,0,0,1…). Raising the
// rate above the fps is no cure: CalculateLoopTimesJob then splits 2–3 steps whose TS fractions multiply the velocity,
// which throws momentum away → visibly stiffer hair. Full research + step math: ECS-Animation-Rukhanka.md "Drive animation
// input once per RENDERED frame", 2026-12-04 bullets. User-validated 12-04 with exactly the constants below.
//
// Fix, while Playing, on every driven dancer's chains (binding: MotionStudio.HairSmooth.Bind.cs):
//   • every rendered frame: m_UpdateRate (comp +0x10) = 0 ⇒ CalculateLoopTimesJob does exactly ONE step per frame, but leaves
//     TS0..2 stale ⇒ we also keep m_TimeScale0 (comp +0x30) = 1.
//   • one step per frame instead of rate·dt steps ⇒ per-step params scaled by r = rate0·dt (smoothed dt, clamped [0.1, 1]):
//       damping d' = 1 − (1−d)^(r^Ed)   elasticity e' = e·r^Ee   PerFrameForce F' = F·r^Ef   stiffness unchanged
//       inert' = 1 − (1−inert)·r        with Ed 1 / Ee 2 / Ef 2.
//     Params live per ENTITY (DynamicBuffer<ParticleTransformBuffer>, so per dancer) — the shared DynamicboneJobBlob is never
//     touched. Rewritten only when the smoothed dt moves > 2 % (≥ 0.25 s apart); checked 1×/s against what we wrote (the
//     game's ECSModelSyncSystem.ApplyDynamicBoneTemplate read-modify-writes the same buffer).
//   • Pause / Stop / drive stop / dancer dropped / dispose (MpShutdown → MpDriveStop): rate, force and particle params back
//     to the captured originals (TS left: the game recomputes it once rate > 0).
//
// Layout (dump.cs release_4.7): DynamicbonejobComponent 1437879 (0xC0) { Entity rigEntity @0, headInfo @0x8 =
// HeadConfigInfo 1437739 {m_UpdateRate @0x8 → +0x10, m_PerFrameForce float3 @0x14 → +0x1C}, headRunTimeData @0x28 =
// HeadRunTimeData 1437751 {m_TimeScale0 @0x8 → +0x30, m_RootParentBoneWorldPos @0x14 → +0x3C}, particleCount @0x9C }.
// ParticleTransformBuffer 1437897 (IBufferElementData, no [InternalBufferCapacity] ⇒ 128/0xB0 = 0 inline ⇒ heap storage) =
// {Entity @0, ParticleInfo 1437789 @0x8} stride 0xB0: m_Damping +0x08, m_Elasticity +0x0C, m_Stiffness +0x10, m_Inert +0x14,
// m_Index +0x20. BufferHeader 1126381 {byte* Pointer @0 (null ⇒ inline at header+16), int Length @8, int Capacity @0xC}
// sits in the chunk column.
//
// Per-frame safety + cost (Plugin-Performance-Rules.md): bound ONCE (cold reflection + the EcsRaw chunk walk, ≤ 1/s on a
// rebind); per frame only raw reads / writes at cached addresses — no reflection, 0 B. Each chunk's range is VirtualQuery'd
// (readable + writable) once per frame, then the chain's column-0 Entity must still equal the bound one (a structural change
// moves entities between chunks → identity fails → the chain is skipped and a cold rebind is scheduled). No
// CompleteDependency (a torn read races the Burst job harmlessly; a 4-byte float write is atomic). The heap particle block is
// VirtualQuery'd only when its header pointer / length change.
internal sealed partial class MotionStudio
{
    private const string HsDjc = "ECSModel.DynamicbonejobComponent", HsPtb = "ECSModel.ParticleTransformBuffer";
    private const int HsMaxBindTries = 5, HsDjcSzMin = 0xB9, HsDjcSzMax = 0xC0;
    private const int HsRateOff = 0x10, HsForceOff = 0x1C, HsTs0Off = 0x30, HsRootOff = 0x3C, HsPCountOff = 0x9C;
    private const int HsPtbSz = 0xB0, HsPDamp = 0x08, HsPElast = 0x0C, HsPStiff = 0x10, HsPInert = 0x14, HsPIndex = 0x20;
    private const float HsRMin = 0.1f, HsRewriteRel = 0.02f, HsRewriteGap = 0.25f, HsDtTau = 0.5f, HsNearHead = 0.2f;
    private const float HsEd = 1f, HsEe = 2f, HsEf = 2f;   // per-step compensation exponents (validated in game 12-04)

    private sealed class HsChain
    {
        public long Key, EntAddr, Comp;   // entity key, its column-0 slot, the component
        public int Range, Slot;           // chunk range index, _mpDancers slot
        public string Kind = "";          // body / head / hair / near-head
        public float Rate0;               // m_UpdateRate at bind
        public long Hdr;                  // its DynamicBuffer<ParticleTransformBuffer> header in the chunk (0 = none)
        public HsState? Hs;               // per-entity originals + what we wrote, shared across rebinds
    }

    // Per chain ENTITY (survives a rebind: a rebind after our writes must not capture our own values as originals).
    private sealed class HsState
    {
        public float Rate0, F0x, F0y, F0z;
        public int N;                                  // particles captured (0 = none / no buffer / failed validation)
        public float[] D0 = Array.Empty<float>(), E0 = Array.Empty<float>(), I0 = Array.Empty<float>();
        public float[] Dw = Array.Empty<float>(), Ew = Array.Empty<float>(), Iw = Array.Empty<float>();
        public float Fwx, Fwy, Fwz;
        public bool Skip;                              // original rate ≤ 0: the game already steps once per frame
        public bool RateWritten, ParamsWritten;
        public long BufPtr;                            // validated (writable) buffer data, re-validated when the header changes
        public int BufLen;
    }

    private readonly List<HsChain> _hsAll = new();
    private readonly Dictionary<long, HsState> _hsState = new();
    private long[] _hsRangeA = Array.Empty<long>(), _hsRangeL = Array.Empty<long>();
    private int[] _hsRangeFrame = Array.Empty<int>();
    private bool[] _hsRangeOk = Array.Empty<bool>();

    private int _hsEpoch = int.MinValue;
    private bool _hsActive, _hsBound, _hsLost, _hsFailLogged, _hsLogged, _hsAdoptLogged;
    private string _hsFailWhy = "";
    private int _hsBindTries, _hsRebinds, _hsLaid;
    private float _hsBindAt, _hsNextBind;
    private float _hsDt = 1f / 60f, _hsParamDt = -1f, _hsNextParam, _hsNextCheck, _hsNextRLog;
    private int _hsRateResets, _hsAdopted, _hsBad, _hsIdxOff, _hsParticles, _hsNoBuf;

    // ── lifecycle (CopyDrive.cs MpDriveStart / MpDriveStop) ─────────────────────────────────────────────────────────
    private void HsOnDriveStart()
    {
        try
        {
            if (_hsEpoch == _mpEpoch.Value) { _hsActive = true; return; }   // Resume after a pause: same Play, same binding
            _hsEpoch = _mpEpoch.Value;
            _hsAll.Clear(); _hsState.Clear();
            _hsBound = _hsLost = _hsFailLogged = _hsLogged = _hsAdoptLogged = false;
            _hsBindTries = _hsRebinds = _hsLaid = 0;
            _hsRateResets = _hsAdopted = _hsBad = _hsIdxOff = _hsParticles = _hsNoBuf = 0;
            _hsBindAt = MpNow + 3f; _hsNextBind = 0f;
            _hsParamDt = -1f; _hsNextParam = _hsNextCheck = _hsNextRLog = 0f;
            _hsDt = Math.Clamp(_mpDrvFrameDt, 1f / 240f, 0.25f);
            _hsActive = true;
        }
        catch (Exception ex) { _hsActive = false; _services.Log.Warning($"[HairSmooth] start failed: {ApMsg(ex)}"); }
    }

    private void HsOnDriveStop()
    {
        try { HsRestore(); }
        catch (Exception ex) { _services.Log.Warning($"[HairSmooth] restore failed: {ApMsg(ex)}"); }
        _hsActive = false;
    }

    // ── per rendered frame (CopyDrive.cs MpDriveLate) — 0 B, raw reads/writes only ─────────────────────────────────
    private void HsFrame()
    {
        if (!_hsActive) return;
        try
        {
            int frame = Time.frameCount;
            // (Re)bind: first time, after a chain moved (structural change), or when a dancer landed / left. Cold; ≤ 1/s;
            // HsMaxBindTries failures in a row end smoothing for this Play (the game's own hair, unchanged).
            bool need = !_hsBound || _hsLost || HsLaidCount() != _hsLaid;
            if (need && MpNow >= _hsNextBind && (_hsBound || HsReadyToBind()))
            {
                HsBind();
                _hsNextBind = MpNow + 1f;
                if (!_hsBound && _hsBindTries >= HsMaxBindTries) { _hsActive = false; HsFailOnce(_hsFailWhy); return; }
            }
            if (_hsBound) HsApply(frame);
        }
        catch (Exception ex) { _hsActive = false; _services.Log.Warning($"[HairSmooth] off for this Play: {ApMsg(ex)}"); }
    }

    private int HsLaidCount()
    {
        int n = 0;
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { Driven: true, Laid: true }) n++;
        return n;
    }

    // Bind once the first dancer's pose is laid (its model is loaded), or after 3 s with whoever has a uid.
    private bool HsReadyToBind()
    {
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Driven: true } d && d.Uid != 0) return d.Laid || MpNow >= _hsBindAt;
        return false;
    }

    // Chunk range ok this frame (VirtualQuery once per chunk per frame) and the slot still holds the bound entity.
    private bool HsLive(HsChain c, int frame)
    {
        int r = c.Range;
        if (_hsRangeFrame[r] != frame)
        {
            _hsRangeFrame[r] = frame;
            _hsRangeOk[r] = MpWritable(_hsRangeA[r], _hsRangeL[r]);
        }
        if (_hsRangeOk[r] && MpEnt(c.EntAddr) == c.Key) return true;
        _hsLost = true;   // rebind next time HsFrame allows (≤ 1/s)
        return false;
    }

    private void HsApply(int frame)
    {
        float dt = Time.unscaledDeltaTime;
        if (dt > 0f && dt < 0.25f) _hsDt += (dt - _hsDt) * Math.Min(1f, dt / HsDtTau);   // EMA ≈ 0.5 s; hitches ignored
        float now = MpNow;
        bool rewrite = _hsParamDt <= 0f || (Math.Abs(_hsDt / _hsParamDt - 1f) > HsRewriteRel && now >= _hsNextParam);
        bool check = !rewrite && now >= _hsNextCheck;
        if (check) _hsNextCheck = now + 1f;
        int live = 0;
        for (int i = 0; i < _hsAll.Count; i++)
        {
            var c = _hsAll[i];
            if (c.Hs is not { Skip: false } s || !HsLive(c, frame)) continue;
            live++;
            long a = c.Comp;
            if (MpF32(a + HsRateOff) != 0f)
            {
                if (s.RateWritten) _hsRateResets++;   // the game put a rate back (Reinitialize / blob reload)
                MpWF32(a + HsRateOff, 0f);
                s.RateWritten = true;
            }
            if (MpF32(a + HsTs0Off) != 1f) MpWF32(a + HsTs0Off, 1f);
            if (rewrite || !s.ParamsWritten) HsWriteParams(c, s);
            else if (check) HsCheck(c, s);
        }
        if (rewrite && live > 0)
        {
            float prev = _hsParamDt;
            _hsParamDt = _hsDt;
            _hsNextParam = now + HsRewriteGap;
            HsLogR(prev, live, now);
        }
    }

    private float HsR(HsState s) => Math.Clamp(s.Rate0 * _hsDt, HsRMin, 1f);

    private void HsWriteParams(HsChain c, HsState s)
    {
        float r = HsR(s);
        float kd = MathF.Pow(r, HsEd), ke = MathF.Pow(r, HsEe), kf = MathF.Pow(r, HsEf);
        long f = c.Comp + HsForceOff;
        s.Fwx = s.F0x * kf; s.Fwy = s.F0y * kf; s.Fwz = s.F0z * kf;
        MpWF32(f, s.Fwx); MpWF32(f + 4, s.Fwy); MpWF32(f + 8, s.Fwz);
        int n = HsBuf(c, s, s.N, out var data);
        for (int k = 0; k < n; k++)
        {
            s.Dw[k] = Math.Clamp(1f - MathF.Pow(Math.Clamp(1f - s.D0[k], 0f, 1f), kd), 0f, 1f);
            s.Ew[k] = Math.Clamp(s.E0[k] * ke, 0f, 1f);
            s.Iw[k] = Math.Clamp(1f - (1f - s.I0[k]) * r, 0f, 1f);
            long e = data + (long)k * HsPtbSz;
            MpWF32(e + HsPDamp, s.Dw[k]); MpWF32(e + HsPElast, s.Ew[k]); MpWF32(e + HsPInert, s.Iw[k]);
        }
        s.ParamsWritten = true;
    }

    // 1×/s: did the game overwrite what we wrote? Equal to the original → it just reset it (rewrite). Different from both →
    // the game set a NEW value (e.g. ApplyDynamicBoneTemplate): adopt it as the original, then rewrite.
    private void HsCheck(HsChain c, HsState s)
    {
        bool dirty = false;
        long f = c.Comp + HsForceOff;
        dirty |= HsSeen(ref s.F0x, s.Fwx, MpF32(f)) | HsSeen(ref s.F0y, s.Fwy, MpF32(f + 4)) | HsSeen(ref s.F0z, s.Fwz, MpF32(f + 8));
        int n = HsBuf(c, s, s.N, out var data);
        for (int k = 0; k < n; k++)
        {
            long e = data + (long)k * HsPtbSz;
            dirty |= HsSeen(ref s.D0[k], s.Dw[k], MpF32(e + HsPDamp)) | HsSeen(ref s.E0[k], s.Ew[k], MpF32(e + HsPElast))
                     | HsSeen(ref s.I0[k], s.Iw[k], MpF32(e + HsPInert));
        }
        if (dirty) HsWriteParams(c, s);
    }

    private bool HsSeen(ref float orig, float written, float cur)
    {
        if (cur == written) return false;
        if (cur != orig && !float.IsNaN(cur))
        {
            orig = cur;
            _hsAdopted++;
            if (!_hsAdoptLogged && MsDiag)
            {
                _hsAdoptLogged = true;
                MsInfo(string.Format(CultureInfo.InvariantCulture,
                    "[HairSmooth] the game changed a chain parameter (now {0:0.####}, we wrote {1:0.####}) — adopted as the new original", cur, written));
            }
        }
        return true;
    }

    // One line per Play (cold, like [MpMouth] baked); the r-change lines (≤ 1/s) only with diagnostics on.
    private void HsLogR(float prevDt, int live, float now)
    {
        if (!_hsLogged)
        {
            _hsLogged = true;
            _hsNextRLog = now + 1f;
            var line = $"[HairSmooth] on {live} chains, particles {_hsParticles}";
            if (_hsNoBuf + _hsBad > 0) line += $" (no buffer {_hsNoBuf}, layout-doubt chains {_hsBad} → rate only)";
            if (MsDiag)
                line += string.Format(CultureInfo.InvariantCulture, "; skipped rate≤0 {0}, m_Index≠i {1}, r={2:0.###} (rate 30 @ {3:0.0} fps)",
                    HsSkipped(), _hsIdxOff, Math.Clamp(30f * _hsDt, HsRMin, 1f), 1f / _hsDt);
            _services.Log.Info(line);
            return;
        }
        if (!MsDiag || now < _hsNextRLog || prevDt <= 0f) return;
        _hsNextRLog = now + 1f;
        MsInfo(string.Format(CultureInfo.InvariantCulture, "[HairSmooth] r {0:0.###} → {1:0.###} ({2:0.0} fps, {3} chains)",
            Math.Clamp(30f * prevDt, HsRMin, 1f), Math.Clamp(30f * _hsDt, HsRMin, 1f), 1f / _hsDt, live));
    }

    private int HsSkipped()
    {
        int n = 0;
        foreach (var c in _hsAll) if (c.Hs is { Skip: true }) n++;
        return n;
    }

    // Originals back on every chain we touched; the next resume rewrites everything.
    private void HsRestore()
    {
        if (_hsState.Count == 0) return;
        int n = HsRestorePass(out int lost);
        if (lost > 0 && _hsBound)
        {
            // A chain moved chunk (structural change) since the last ≤ 1/s rebind: one cold rebind finds its new slot.
            try { HsBind(); } catch (Exception ex) { _services.Log.Warning($"[HairSmooth] restore rebind failed: {ApMsg(ex)}"); }
            n += HsRestorePass(out lost);
        }
        foreach (var s in _hsState.Values) s.RateWritten = s.ParamsWritten = false;   // gone entities: nothing left to restore
        _hsParamDt = -1f;
        if (n + lost > 0)
            MsInfo($"[HairSmooth] restored originals on {n} chains ({lost} gone; game rate resets seen {_hsRateResets}, originals adopted {_hsAdopted}, rebinds {_hsRebinds})");
    }

    private int HsRestorePass(out int lost)
    {
        int frame = Time.frameCount, n = 0;
        lost = 0;
        for (int i = 0; i < _hsAll.Count; i++)
        {
            var c = _hsAll[i];
            if (c.Hs is not { } s || (!s.RateWritten && !s.ParamsWritten)) continue;
            if (!HsLive(c, frame)) { lost++; continue; }
            HsRestoreChain(c, s);
            n++;
        }
        return n;
    }

    private void HsRestoreChain(HsChain c, HsState s)
    {
        if (s.RateWritten) MpWF32(c.Comp + HsRateOff, s.Rate0);
        if (s.ParamsWritten)
        {
            long f = c.Comp + HsForceOff;
            MpWF32(f, s.F0x); MpWF32(f + 4, s.F0y); MpWF32(f + 8, s.F0z);
            int n = HsBuf(c, s, s.N, out var data);
            for (int k = 0; k < n; k++)
            {
                long e = data + (long)k * HsPtbSz;
                MpWF32(e + HsPDamp, s.D0[k]); MpWF32(e + HsPElast, s.E0[k]); MpWF32(e + HsPInert, s.I0[k]);
            }
        }
        s.RateWritten = s.ParamsWritten = false;
    }

    private void HsFailOnce(string why)
    {
        if (_hsFailLogged) return;
        _hsFailLogged = true;
        _services.Log.Warning("[HairSmooth] " + why + " — the game's own hair physics this Play");
    }
}
