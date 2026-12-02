using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Stellar.PhotoStudio;

// TODO(before release): delete the `mpmouth` probe (Engine.MouthProbe*.cs + its hooks in Engine.cs / FrameHook.cs / Face.cs) —
// the shipped blended mouth is MotionStudio.MouthBake.cs / MouthPlay.cs; kept only while that is validated in game.
//
// Motion Studio — `mpmouth` DEV PROBE (no UI, research only): checks the "baked mouth clip" route for BLENDED MMD lip-sync
// (Face-Expression-Animation.md "Baked mouth clip research"). Today the head plays ONE manual clip per layer (the strongest
// vowel) → the mouth snaps between shapes. The idea: bake our own head clip whose mouth-bone poses are the weighted mix of
// the vowel clips, and play / scrub it on the head's own ECS model with ECSModelResourceManager.PlayClip (the body route).
//
// Open questions this probe answers (one command each, run in order):
//   uid    — is the head its own ECS model? head uid (ECSAnimHeadController.ecsUID_) vs body uid, is it in modelDict_?
//   rig    — the head rig (rigdump on the head uid): bone count / hashes / refPose
//   clips  — vowel + def clip internals: flags, additive ref time, which bones/curves each keys, do the hashes resolve in
//            the head rig, which bones actually DIFFER between vowels (= what a bake must write)
//   ctrl   — the head ControllerBlob: per-layer {avatarMaskIndex, blendingMode} — is the mouth layer (6) Override or
//            Additive (decides absolute vs delta bake), and which bones its mask lets through
//   play   — does a COPY of a game vowel clip, played by us on head layer 6, render (= our blob route works on the head)?
//   blend  — does a baked 1-frame mix of two vowels render as an in-between mouth?
//   state  — what the head layers are playing right now + the probe's status
//   ishape / shapes — live tuning of the SHIPPED blended mouth's い composition / print the shape table (.MouthProbeTune.cs)
//   stage  — every model we made (copies, clones, monsters, ghosts): in the stage list?, laid / driven, body layer state (.MouthProbeStage.cs)
//
// Channel (dormant unless the framework Developer Mode is ON — C:\Users\Public is world-writable, so a release must not
// listen there for everyone): one command per line in C:\Users\Public\gamectl\mpmouth\cmd.txt. The engine's 250 ms poll
// stats the file (one File.Exists while Developer Mode is on, nothing otherwise), reads + deletes it, truncates out.txt and
// runs each line. Every result line goes to the BepInEx log with a [MpMouth] prefix AND is appended to out.txt as it is
// produced. Lines may start with or without "mpmouth". Target: `me` (default) or `copyN` (stage copy N) anywhere in a line.
//
// Safety: every command is cold (reflection is fine) and wrapped — a failure is one log line. Raw native reads go through
// the VirtualQuery'd readers of MotionStudio.EcsRaw.cs / the header-gated blob copies of Engine.ClipBlob.cs / Engine.Rig.cs.
// Clip loads never await: ApClipLoadStart + the engine poll (Status, then GetResult once) — the FacePreload hold pattern;
// held game clips are never released (leaked at dispose, like every LoadClip ref we take). Our own blobs are freed only
// 1.5 s after their layer stopped. While the probe plays on a dancer, Motion Studio's face sends skip that dancer.
internal sealed partial class MotionStudio
{
    private const string MmDir = @"C:\Users\Public\gamectl\mpmouth";
    private static readonly string MmCmdPath = Path.Combine(MmDir, "cmd.txt");
    private static readonly string MmOutPath = Path.Combine(MmDir, "out.txt");
    private static readonly CultureInfo MmInv = CultureInfo.InvariantCulture;
    private const float MmLoadWaitSec = 12f;

    private sealed class MmTarget
    {
        public int Slot;
        public string Who = "";
        public object Model = null!, Hc = null!;
        public uint BodyUid, HeadUid;
        public string BasePrefix = "", MouthPrefix = "", DefName = "", UidHow = "";
    }

    private readonly List<string> _mmWait = new();   // clip names a deferred command waits for
    private Action? _mmAfter;                        // that command's continuation (runs once the loads settled)
    private string _mmWhat = "";
    private float _mmWaitUntil;
    private bool _mmDirMade;

    // ── poll (engine 250 ms) ──────────────────────────────────────────────────────────────────────────────────────
    private void MmPoll()
    {
        if (_mmAfter != null) MmWaitTick();
        if (_mmClip != null) MmPlayWatch();   // ≤ 1 Hz target check + frame-error report while the probe plays
        bool dev;
        try { dev = _services.Framework.DeveloperMode; } catch { dev = false; }
        if (!dev) return;
        if (!_mmDirMade) { _mmDirMade = true; try { Directory.CreateDirectory(MmDir); } catch { } }
        if (!File.Exists(MmCmdPath)) return;
        string[] lines;
        try { lines = File.ReadAllLines(MmCmdPath); File.Delete(MmCmdPath); }
        catch (IOException) { return; }   // the writer still holds it — next poll
        catch (Exception ex) { _services.Log.Warning($"[MpMouth] cmd read failed: {ex.Message}"); return; }
        try { File.WriteAllText(MmOutPath, ""); } catch { }
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            MmLine("> " + line);
            try { MmRun(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
            catch (Exception ex) { MmLine($"command failed: {ApMsg(ex)}"); }
        }
    }

    // Cold only (commands / reports) — never from the per-frame play.
    private void MmLine(string s)
    {
        _services.Log.Info("[MpMouth] " + s);
        try { File.AppendAllText(MmOutPath, s + Environment.NewLine); } catch { }
    }

    private void MmRun(string[] a)
    {
        int i = a.Length > 0 && a[0].Equals("mpmouth", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        string sub = i < a.Length ? a[i++].ToLowerInvariant() : "help";
        int slot = 0;
        var args = new List<string>();
        for (; i < a.Length; i++)
        {
            var t = a[i];
            if (t.Equals("me", StringComparison.OrdinalIgnoreCase)) slot = 0;
            else if (t.StartsWith("copy", StringComparison.OrdinalIgnoreCase) && int.TryParse(t.AsSpan(4), NumberStyles.Integer, MmInv, out var n)) slot = n;
            else args.Add(t);
        }
        switch (sub)
        {
            case "uid":   MmUidCmd(slot); break;
            case "rig":   MmRigCmd(slot, args); break;                // Engine.MouthProbeClips.cs
            case "clips": MmClipsCmd(slot); break;                    // Engine.MouthProbeClips.cs
            case "ctrl":  MmCtrlCmd(slot); break;                     // Engine.MouthProbeCtrl.cs
            case "state": MmStateCmd(slot); break;                    // Engine.MouthProbeCtrl.cs
            case "play":  MmPlayCmd(slot, args); break;               // Engine.MouthProbeBake.cs
            case "blend": MmBlendCmd(slot, args); break;              // Engine.MouthProbeBake.cs
            case "stop":  MmStop("stop command"); break;
            case "ishape": MmIShapeCmd(args); break;                  // Engine.MouthProbeTune.cs
            case "shapes": MmShapesCmd(); break;                      // Engine.MouthProbeTune.cs
            case "stage": MmStageCmd(); break;                        // Engine.MouthProbeStage.cs
            default:
                MmLine("usage: mpmouth uid | rig [extraBoneNames…] | clips | ctrl | state | play <clip> [layer=6] [w=1] [t=1] [fade=0.05] [newhash] " +
                       "| blend <a> <b> <wa> <wb> [layer=6] [fade=0.05] | stop | ishape [<openPct> [haPct] [smilePct]] | shapes | stage" +
                       "   — target: me (default) | copyN. Clip = short (m_open_03), def, or a full as_… name");
                break;
        }
    }

    // ── target ────────────────────────────────────────────────────────────────────────────────────────────────────
    private object? MmModelOf(int slot)
    {
        if (slot == 0) { var ent = ApPlayerEntity(); return ent == null ? null : ApGet(ent, "Model"); }
        return MpDancerAt(slot)?.Model;
    }

    private MmTarget? MmResolve(int slot)
    {
        string who = slot >= 0 && slot < MpSlotNames.Length ? MpSlotNames[slot] : $"slot {slot}";
        var model = MmModelOf(slot);
        if (model == null) { MmLine($"{who}: no model (not in world / no such copy)"); return null; }
        var hc = ApFaceHeadComp(model);
        if (hc == null) { MmLine($"{who}: AnimHeadComp null"); return null; }
        var t = new MmTarget { Slot = slot, Who = who, Model = model, Hc = hc, BodyUid = ApModelOf(model).Uid };
        t.HeadUid = MmHeadUid(hc, model, out t.UidHow);
        var baseName = ApCall(hc, "GetEyeBaseClipName")?.ToString() ?? "";
        if (baseName.EndsWith("def", StringComparison.Ordinal) && baseName.Length > 3)
        {
            t.DefName = baseName;
            var f = new MpFace { Hc = hc, Prefix = baseName.Substring(0, baseName.Length - 3) };
            MpFaceResolvePrefixes(f, model);   // same per-region rule as the Face chip (FacePrefix.cs)
            t.BasePrefix = f.Prefix;
            t.MouthPrefix = f.LayerPrefix[3];
        }
        else MmLine($"{who}: eye base clip '{baseName}' has no _def suffix — prefixes unknown, pass full as_… names");
        return t;
    }

    // short → full clip name: "def" = the eye base clip (as_…_def), "as_…" as given, else the mouth-region prefix + short.
    private static string MmFull(MmTarget t, string s) =>
        s.StartsWith("as_", StringComparison.Ordinal) ? s : s == "def" ? t.DefName : t.MouthPrefix + s;

    // Head ECS uid three ways (reflection field, the comp's own ecsUID getter, raw offsets) + the head GameObject's ECSUid.
    // Returns the first non-zero; `how` lists every reading so a mismatch is visible.
    private uint MmHeadUid(object hc, object model, out string how)
    {
        var parts = new List<string>();
        uint best = 0;
        void Take(string tag, object? v)
        {
            if (v is uint u) { parts.Add($"{tag}={u}"); if (best == 0 && u != 0) best = u; }
            else parts.Add($"{tag}=n/a");
        }
        var ecs = ApCastIfRuntime(hc, "Panda.ZGame.ECSAnimHeadComp");
        parts.Add($"comp={ApRtType(hc)}");
        try { var ctrl = ecs == null ? null : ApGet(ecs, "controller_"); Take("controller_.ecsUID_", ctrl == null ? null : ApGet(ctrl, "ecsUID_")); }
        catch (Exception ex) { parts.Add($"controller_.ecsUID_ threw {ApMsg(ex)}"); }
        try { Take("ecsUID", ecs == null ? null : ApGet(ecs, "ecsUID")); }
        catch (Exception ex) { parts.Add($"ecsUID threw {ApMsg(ex)}"); }
        try
        {
            MpFaceResolveOffsets();
            int uidOff = MpFaceFieldOffset("Panda.ZGame.ECSAnimHeadController", "ecsUID_");
            if (uidOff <= 0) uidOff = 0x18;
            long hp = (long)MpPtrOf(ecs ?? hc);
            long cp = hp != 0 && MpReadable(hp + _mpFaceCtrlOff, 8) ? MpI64(hp + _mpFaceCtrlOff) : 0;
            Take($"raw@0x{_mpFaceCtrlOff:X}/0x{uidOff:X}", cp != 0 && MpReadable(cp + uidOff, 4) ? (uint)MpI32(cp + uidOff) : null);
        }
        catch (Exception ex) { parts.Add($"raw threw {ApMsg(ex)}"); }
        try
        {
            var head = ApGet(model, "HeadComp");
            var go = head == null ? null : ApGet(head, "HeadGameObject");
            var eg = go == null ? null : ApCastIfRuntime(go, "Panda.ZGame.ECSZModelGameObject");
            Take("HeadComp.HeadGameObject.ECSUid", eg == null ? null : ApGet(eg, "ECSUid"));
        }
        catch (Exception ex) { parts.Add($"HeadGameObject threw {ApMsg(ex)}"); }
        how = string.Join(" ", parts);
        return best;
    }

    // ── uid ───────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MmUidCmd(int slot)
    {
        var t = MmResolve(slot);
        if (t == null) return;
        MmLine($"uid {t.Who}: body={t.BodyUid} head={t.HeadUid} {(t.HeadUid != 0 && t.HeadUid != t.BodyUid ? "(separate ECS model)" : t.HeadUid == t.BodyUid ? "(SAME as body?)" : "(head uid not found)")}");
        MmLine($"  readings: {t.UidHow}");
        MmLine($"  modelDict_: body {MmDictLine(t.BodyUid)} · head {MmDictLine(t.HeadUid)}");
        MmLine($"  prefixes: base={t.BasePrefix} mouth={t.MouthPrefix} def={t.DefName}");
    }

    private string MmDictLine(uint uid)
    {
        if (uid == 0) return "uid 0";
        try { return MmInModelDict(uid, out var nh) ? $"yes nameHash={nh}" : "NO"; }
        catch (Exception ex) { return "read failed " + ApMsg(ex); }
    }

    // modelDict_[uid] present? (read-only hand walk, Engine.Rig.cs ApMapRead) → its nameHash hex.
    private unsafe bool MmInModelDict(uint uid, out string nameHash)
    {
        nameHash = "";
        byte* fld = stackalloc byte[16];
        if (!ApStaticFieldRaw("modelDict_", fld, 16)) return false;
        var md = ApMapRead(*(IntPtr*)fld, 4, ApModelDataSz, "modelDict_");
        if (md == null) return false;
        var key = BitConverter.GetBytes(uid);
        foreach (var idx in md.Used)
            if (ApKeyEq(md, idx, key, 0)) { nameHash = ApHex(md.Vals, idx * ApModelDataSz + 4, 16); return true; }
        return false;
    }

    // ── deferred commands: wait for clip loads (held through ApClipLoadStart; the engine poll completes them) ────────
    private void MmNeed(IEnumerable<string> names, string what, Action then)
    {
        if (_mmAfter != null) { MmLine($"busy: still waiting for clip loads of '{_mmWhat}' — try again shortly"); return; }
        _mmWait.Clear();
        foreach (var n in names)
        {
            if (string.IsNullOrEmpty(n) || _apClips.ContainsKey(n) || _mmWait.Contains(n)) continue;
            ApClipLoadStart(n);
            if (!_apClips.ContainsKey(n)) _mmWait.Add(n);
        }
        if (_mmWait.Count == 0) { then(); return; }
        _mmAfter = then;
        _mmWhat = what;
        _mmWaitUntil = _services.Framework.TimeNow + MmLoadWaitSec;
        MmLine($"{what}: loading {_mmWait.Count} clip(s) — result follows when they are held");
    }

    private void MmWaitTick()
    {
        bool loading = false;
        foreach (var l in _apClipLoads) if (_mmWait.Contains(l.Name)) { loading = true; break; }
        if (loading && _services.Framework.TimeNow < _mmWaitUntil) return;
        var then = _mmAfter;
        _mmAfter = null;
        foreach (var n in _mmWait) if (!_apClips.ContainsKey(n)) MmLine($"clip '{n}' NOT held (load failed / unknown name / timed out)");
        try { then?.Invoke(); }
        catch (Exception ex) { MmLine($"{_mmWhat} failed: {ApMsg(ex)}"); }
    }

    // ── formatting ────────────────────────────────────────────────────────────────────────────────────────────────
    private static string MmF(double v) => v.ToString("0.#####", MmInv);
    private static string MmV(Vmd.V3 v) => $"({MmF(v.X)},{MmF(v.Y)},{MmF(v.Z)})";
    private static string MmQ(Vmd.Q4 q) => $"q({MmF(q.X)},{MmF(q.Y)},{MmF(q.Z)},{MmF(q.W)})";

    private static string MmHex(byte[] h) => Convert.ToHexString(h).ToLowerInvariant();
}
