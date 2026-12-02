using System;
using System.Globalization;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the STAGE (approved redesign 2026-11-18, motion-player-APPROVED.md; addendum 20 COPIES): "You" + up to 20 local
// photo copies, each with its own motion (or Stand still). Slot 0 is always You; copies are packed into 1..20 (removing
// Copy 2 of 3 makes the old Copy 3 the new Copy 2), so the rows never have holes and empty slots sit at the bottom.
//
// Copies: "Add copy here" = ZAnimActionPlayMgr.CloneModelForPhoto(PlayerEnt) — the game puts the copy where you stand,
// facing your way. The model loads asynchronously, so each copy is polled for readiness (ECSUid + mesh + Hip_J,
// MpTargetReady) by the 10 Hz tick until it answers, and only then joins the shared clock (a copy that turns ready while
// the group is already playing simply starts at the current shared time). ✕ / Remove copies / logout / dispose =
// RecyclePhotoModel per copy. The copies are OURS, not the Anim Probe's single `clone` (_apClone stays the probe's).
//
// ⚠️ UNVERIFIED: the game's photo mode makes one clone per party MEMBER (camerasys_member_data.lua), we have only ever
// made ONE clone of the player. Several CloneModelForPhoto(PlayerEnt) calls may return the same model or recycle the
// earlier one. So every add checks the returned IL2CPP pointer against the copies we hold, and the moment a copy turns
// ready its uid is checked against You + every other copy, and every earlier copy is re-resolved to see it still has its
// uid. Any clash → [MpStage] BLOCK line (out.txt + log), red status, and no further adds. `mpstage` prints the lot.
internal sealed partial class MotionStudio
{
    // 20 copies (addendum 20 COPIES): every per-dancer array below and in the other partials is sized MpSlots (21);
    // the STAGE rows are a pooled scrolling list, so the window keeps its height (MotionStudio.StagePanel.cs).
    private const int   MpMaxCopies = 20, MpSlots = MpMaxCopies + 1;
    private const int   MpManyDancers = 12;    // header warns "many dancers, FPS may drop" while playing with this many
    private const float MpReadySlowAfter = 15f;   // a copy still loading after this is polled at 1 Hz (and logged once)

    private sealed class MpDancer
    {
        public bool IsYou;
        public object? Model;          // copy: its ZModel (ours to recycle); You: null (resolved fresh each time)
        public IntPtr Ptr;             // copy: IL2CPP object pointer at creation (distinctness check)
        public uint Uid;               // last resolved ECSUid (0 = not yet)
        public bool Ready, Mesh, Hip;
        public float Created, NextPoll;
        public bool SlowLogged;
        public MpFile? Motion;         // null = Stand still
        public int MotionIdx;          // its index in _mpMotionOptions (0 = Stand still), kept in step with Motion
        public readonly System.Collections.Generic.List<MpFile> Layers = new(3);   // face / lip / any .vmd on top of Motion, in order (≤ 3,
                                       // MotionStudio.Layers.cs); part of the clip key
        public MpNeed? Need;           // the clip this dancer waits for while the group loads
        public MpClip? Clip;           // the clip it plays in the group on stage (null = not in it)
        public MpNeed? Swap;           // new file set picked WHILE playing, queued for conversion (MotionStudio.HotSwap.cs)
        public bool Driven;            // driven right now (You: false once you walked away)
        public bool Laid;              // its first PlayClip (SetAnimatorLayerData + fade-in) was sent
        public bool ActCleared;        // the game's action/emote was cleared off it this group (MotionStudio.ActionClear.cs)
        public bool IsMonster;         // an Add monster dancer (no game emotes → never cleared)
        public string SrcCharId = "";  // Clone player: the charId it was summoned by (Save setup "source", .SongRestore.cs)
        public int SrcModelId;         // Add monster: the body ModelID it was made from (same use)
        public float LastNorm = -1f;   // last normTime sent (skip unchanged)
        public MpFace? Face;           // face driven (MotionStudio.Face.cs); null = normal game face
        public bool FaceTried;         // attach attempted this group (a failure isn't retried every tick)
        public int Ghost;              // 0 = photo copy; else a model that is not a clone of you (MotionStudio.Ghost.cs kind):
                                       // a Clone player summon or an Add monster model — own rig, own idle
        public string? Label;          // row label instead of "Copy N" (Clone player: the player's name)
        public ISummoned? Summon;      // Clone player: the framework summon that owns Model (MotionStudio.Summon.cs) — never
                                       // recycled here, Release()d; null once released (by us or elsewhere)
        public Action? SummonHook;     // its StateChanged handler (Released elsewhere → the row goes)
        public bool Gone;              // its summon was released elsewhere mid-load: dead row, removed once the load ends
        public double Skirt = -1;      // skirt-follow override 0..1 for THIS dancer (-1 = the global setting); not saved,
                                       // dies with the copy (MotionStudio.Skirt.cs)
        public int SkirtMode = -1;     // skirt weight-mode override: -1 = global, 0 = fixed, 1 = dynamic (same lifetime)
        public int SkirtPivot = -1;    // skirt pivot override: -1 = global, 0 = shared (hip joint), 1 = own root (same lifetime)
        public string RigHash = "";    // the rig its clip was converted on at the last Play all (MotionStudio.Rigs.cs)
        public MpPlace? Place;         // Place mode anchor + offsets (MotionStudio.Place.cs); lives and dies with the copy
        public bool UiAddLine;         // card: "+ Add a file" was clicked → an empty layer line waits for a pick (.DancerLines.cs)
        public long IdleClip;          // non-You dancer: the game idle clip root its L0 played when it landed (0 = none), its
        public int IdleLen; public ulong IdleHash;   // blob header Length + Hash then — Stop replays it (.ReleaseIdle.cs)
        public float IdleRetryUntil;   // > 0 = the landing snapshot found no clip yet, retried until then (.IdleBase.cs)
        public bool PoseFile;          // NOT a stage dancer: a POSE panel person wearing a pose file (.Pose.cs) — the
                                       // off-stage release verify still runs for it (.StopVerify.cs)
    }

    private readonly MpDancer?[] _mpDancers = new MpDancer?[MpSlots];   // [0] = You (always), [1..20] = copies, packed
    private int _mpCopyCount;
    private bool _mpCloneBlocked;      // the game handed back a duplicate / dropped an earlier copy → no more adds
    private string _mpCloneBlockWhy = "";

    private static readonly string[] MpSlotNames = BuildSlotNames();   // "You", "Copy 1" .. "Copy 20" (built once)

    private static string[] BuildSlotNames()
    {
        var a = new string[MpSlots];
        a[0] = "You";
        for (int i = 1; i < a.Length; i++) a[i] = "Copy " + i.ToString(CultureInfo.InvariantCulture);
        return a;
    }

    private MpDancer MpYou => _mpDancers[0] ??= new MpDancer { IsYou = true, Ready = true };
    private MpDancer? MpDancerAt(int slot) => slot >= 0 && slot <= _mpCopyCount ? _mpDancers[slot] : null;
    private bool MpCanAddCopy => MpStageUsed < MpMaxCopies && !_mpCloneBlocked && _mpState != MpState.Loading;
    // Copies on stage + Clone player summons not landed yet + an Add monster add in flight (each holds a slot from the
    // click on, .Summon.cs / .Monster.cs).
    private int MpStageUsed => _mpCopyCount + _msSumAdds.Count + (MpMonBusy ? 1 : 0);
    // Row label: the cloned player's / monster's name, else the localized "Copy N" / "You" (MotionStudio.Text.cs).
    private string MpRowName(int slot) => MpDancerAt(slot)?.Label ?? MpSlotName(slot);
    private bool MpCanRemoveCopies => (_mpCopyCount > 0 || _msSumAdds.Count > 0 || MpMonBusy) && _mpState != MpState.Loading;

    private void MpStageLog(string s) => ApLine("[MpStage] " + s);   // out.txt + BepInEx log (cold paths only)

    private static IntPtr MpPtrOf(object o) => o is Il2CppObjectBase b ? b.Pointer : IntPtr.Zero;

    // ── add / remove ──────────────────────────────────────────────────────────────────────────────────────────────
    private void MpAddCopy()
    {
        if (!MpCanAddCopy) return;
        _mpErr = "";
        MpStatusDirty();
        int n = _mpCopyCount + 1;
        object? model;
        try { model = ApClonePhotoModel(); }
        catch (Exception ex) { MpStageLog($"add copy {n}: CloneModelForPhoto threw {ApMsg(ex)}"); model = null; }
        if (model == null) { MpFail("ms.err.copy"); return; }
        var ptr = MpPtrOf(model);
        for (int i = 1; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { } o && ptr != IntPtr.Zero && o.Ptr == ptr)
            {
                // Same object as a copy we hold: NOT recycled here (that would delete copy i), just not added twice.
                MpBlockClones($"add copy {n}: CloneModelForPhoto returned the SAME model as copy {i} (ptr 0x{(long)ptr:X})");
                return;
            }
        var d = new MpDancer { Model = model, Ptr = ptr, Created = MpNow, NextPoll = MpNow };
        _mpDancers[n] = d;
        _mpCopyCount = n;
        MpStageAppended();   // the STAGE list scrolls to the new bottom row (.StagePanel.cs)
        MpStageLog($"add copy {n}: model ptr=0x{(long)ptr:X} ({ApRtType(model)}); {n} cop{(n == 1 ? "y" : "ies")} held");
        MpCheckReady(d, n);   // usually not yet: the model loads over the next ticks
    }

    private void MpRemoveCopyAt(int slot)
    {
        if (slot < 1 || slot > _mpCopyCount || _mpState == MpState.Loading) return;
        var d = _mpDancers[slot]!;
        MpDancerLetGo(d, reset: false);   // its layers die with the model
        MpRecycle(d, slot);
        for (int i = slot; i < _mpCopyCount; i++) _mpDancers[i] = _mpDancers[i + 1];
        _mpDancers[_mpCopyCount] = null;
        _mpCopyCount--;
        MpPartRecalc();
        MpAfterGroupChange();
    }

    private void MpRemoveAllCopies()
    {
        if (!MpCanRemoveCopies) return;
        MsRestoreCancel("Clear");         // a saved line-up still being rebuilt (.SongRestore.cs)
        MsSumCancelWindow("Remove copies");   // a Clone player add in flight would land a moment later otherwise
        if (MpMonBusy) MpMonClear("Remove copies");   // so would an Add monster / mpmon add (.Monster.cs)
        for (int i = _mpCopyCount; i >= 1; i--) MpRemoveCopyAt(i);
        MsOrphanSweep("Clear");   // any model we made that the list lost track of goes too (MotionStudio.Made.cs)
    }

    private void MpRecycle(MpDancer d, int slot)
    {
        if (d == _plD) MpPlaceExit("copy removed");   // ✕ / Clear / logout: Place mode ends with its copy (.Place.cs)
        if (d.Model == null) return;
        try
        {
            uint uid = d.Uid;
            if (uid == 0) { try { uid = ApModelOf(d.Model).Uid; } catch { } }
            ApClipForgetUid(uid);   // a later clip free must not stop a dead uid's layers
            MpClothForgetUid(uid);  // nor may a pending cloth re-enable reach it (.Cloth.cs)
            if (d.Summon is { } s)
            {
                // The framework owns a summon's model: released, never recycled here. d.Summon cleared FIRST, so its
                // Released event doesn't come back as "released elsewhere" (MotionStudio.Summon.cs).
                d.Summon = null;
                if (d.SummonHook != null) s.StateChanged -= d.SummonHook;
                s.Release();
                MpStageLog($"copy {slot}: summon released (uid {uid})");
            }
            else if (d.Ghost != 0 ? MpGhostRecycle(d.Model, d.Ghost) : ApRecyclePhotoModel(d.Model))
                MpStageLog($"copy {slot}: recycled (uid {uid}){(d.Ghost != 0 ? " (ghost)" : "")}");
        }
        catch (Exception ex) { MpStageLog($"copy {slot}: recycle failed {ApMsg(ex)}"); }
        d.Model = null;
        d.Ready = false;
    }

    private void MpBlockClones(string why)
    {
        _mpCloneBlocked = true;
        _mpCloneBlockWhy = why;
        MpStageLog("BLOCK " + why + " — no more copies this session");
        MpFail("ms.err.noMoreCopies");
    }

    // ── readiness (10 Hz tick while a copy loads; reflection only during that window) ────────────────────────────
    private bool MpAnyCopyLoading()
    {
        for (int i = 1; i <= _mpCopyCount; i++) if (_mpDancers[i] is { Ready: false, Model: not null }) return true;
        return false;
    }

    private void MpPollReady()
    {
        for (int i = 1; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null || d.Ready || d.Model == null || MpNow < d.NextPoll) continue;
            MpCheckReady(d, i);
        }
    }

    private void MpCheckReady(MpDancer d, int slot)
    {
        float age = MpNow - d.Created;
        d.NextPoll = MpNow + (age > MpReadySlowAfter ? 1f : 0f);
        try { d.Ready = MpTargetReady(ApModelOf(d.Model!), d); }
        catch { d.Ready = false; }
        if (!d.Ready)
        {
            if (!d.SlowLogged && age > MpReadySlowAfter)
            {
                d.SlowLogged = true;
                MpStageLog($"copy {slot}: still not ready after {MpReadySlowAfter:0} s (uid={d.Uid} mesh={d.Mesh} Hip_J={d.Hip})");
            }
            return;
        }
        MpStageLog($"copy {slot}: ready uid={d.Uid} after {age.ToString("0.00", CultureInfo.InvariantCulture)} s");
        // A copy of you made mid-emote starts inside that emote (CloneModelForPhoto copies your live action state):
        // back to plain idle before anything drives it (MotionStudio.ActionClear.cs).
        MpClearGameAction(d, $"copy {slot} ready", idle: true);
        MpIdleSnap(d, "landed");   // its game idle clip for Stop (take 4: PlayCurrentState failed on a photo copy, .ReleaseIdle.cs)
        MpVerifyCopies(slot);
        MpStatusDirty();
    }

    // A copy just turned ready: its uid must differ from yours and every other copy's, and every earlier copy must still
    // resolve to the uid it had (the game might recycle the first photo model when a second one is made).
    private void MpVerifyCopies(int slot)
    {
        var d = _mpDancers[slot]!;
        uint me = 0;
        try { me = ApPlayerEntity() == null ? 0 : ApResolveModel(clone: false)?.Uid ?? 0; } catch { }
        if (me != 0 && d.Uid == me) { MpBlockClones($"copy {slot}: uid {d.Uid} is YOUR uid"); return; }
        var sb = new StringBuilder();
        int intact = 0;
        for (int i = 1; i <= _mpCopyCount; i++)
        {
            if (i == slot || _mpDancers[i] is not { Ready: true, Model: not null } o) continue;
            uint now = 0;
            try { now = ApModelOf(o.Model).Uid; } catch { }
            if (o.Uid == d.Uid) { MpBlockClones($"copy {slot}: uid {d.Uid} == copy {i}'s uid"); return; }
            if (now != o.Uid)
            {
                MpBlockClones($"copy {i}: uid {o.Uid} -> {now} after copy {slot} was made (recycled by the game?)");
                return;
            }
            intact++;
            sb.Append(' ').Append(i).Append('=').Append(o.Uid);
        }
        MpStageLog($"verify: copy {slot} uid {d.Uid} distinct from you ({me}); {intact} other ready cop(ies) intact:{sb}");
    }

    // ── motion pick ───────────────────────────────────────────────────────────────────────────────────────────────
    private void MpPickMotion(int slot, int option)
    {
        var d = MpDancerAt(slot);
        if (d == null) return;
        var f = option <= 0 ? null : MpFileAt(option - 1);
        if (f == d.Motion) return;
        if (_mpState == MpState.Loading) MpCancel();
        d.Motion = f;
        d.MotionIdx = f == null ? 0 : option;
        _mpErr = "";
        // Playing: the dancer keeps dancing and switches to the new motion in step once it's converted (MotionStudio.
        // HotSwap.cs). Otherwise (frozen / Stand still / file not readable) it stops (back to idle) and the next Play all
        // picks the new motion up.
        if (d.Clip != null && !MsHotSwap(d)) { MpDancerLetGo(d, reset: true); MpAfterGroupChange(); }
        MpPartRecalc();
        if (f?.Last == MpBad) MpFailBadFile(f);
        MpStatusDirty();
    }

    // After a Refresh: point each dancer at the same file (by path) in the new listing, else Stand still.
    private void MpRemapMotions()
    {
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null) continue;
            MpRemapLayers(d);   // MotionStudio.Layers.cs
            if (d.Motion == null) continue;
            MpFile? keep = null;
            int idx = 0;
            for (int k = 0; k < _mpFiles.Count; k++)
                if (_mpFiles[k].Path.Equals(d.Motion.Path, StringComparison.OrdinalIgnoreCase)) { keep = _mpFiles[k]; idx = k + 1; break; }
            d.Motion = keep;
            d.MotionIdx = idx;
        }
        MpPartRecalc();
    }
}
