using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — "move copy here" (was the card pin; since Place mode 2026-12-02 it is the Place popover's "To me" pill and
// the `mpmove <slot>` probe; it also sets the copy's new Place ANCHOR, MotionStudio.Place.cs). The copy jumps to
// where you stand, facing your way. It is the SAME photo-copy model (no re-clone), so its ECSUid, motion pick, clip and
// place on the shared clock are untouched: a playing copy keeps dancing in sync from the new spot, a frozen one keeps its
// pose (its LastNorm is cleared so the frozen re-pose sends the pose once more, in case the move reset anything).
//
// How: the game's own photo-mode "bring this member to me" (camera_member_vm.lua:825-829 RefreshPartnerNPCPosition) reads
// PlayerEnt:GetLocalAttrVirtualPos()/GetLocalAttrVirtualRot() and writes model:SetAttrGoPosition/SetAttrGoRotation; the
// photo team editor rotates its CloneModelForPhoto members the same way (camerasys_team_edit_tpl.lua:963). Here the
// instance methods ZModel.SetAttrGoPosition(Vector3) / SetAttrGoRotation(Quaternion) (dump.cs 260257/260265, by value —
// no `in` struct) are called by reflection on the click (cold path). Fallback spot: your model's GetAttrGoPosition/Rotation.
//
// Feedback (house R13): the row tile flashes green ~1 s with a green "✓" in place of the pin; the header status line reads
// "✓ Moved Copy N to your spot" for ~3 s. Keyed by dancer identity + time, so a row that shifts (✕ on an earlier copy)
// doesn't carry the flash to the wrong dancer.
internal sealed partial class MotionStudio
{
    private const float MpMoveFlashSec = 1f, MpMoveNoteSec = 3f;

    private MpDancer? _mpMoveFlash;
    private float _mpMoveFlashAt = -100f;
    private int _mpMoveFlashSlot;

    private bool MpMoveFlashing(int slot) =>
        _mpMoveFlash != null && MpDancerAt(slot) == _mpMoveFlash && MpNow - _mpMoveFlashAt < MpMoveFlashSec;

    private ColorRgba MpStageRowFill(int slot) =>
        MpMoveFlashing(slot) ? Over(StatusOn with { A = 0.22f }, TileColor()) : TileColor();

    // Place popover "To me" (and `mpmove <slot>`). Works while the group loads too.
    private void MpMoveCopyHere(int slot)
    {
        var d = MpDancerAt(slot);
        if (d == null || d.IsYou || d.Model == null) return;
        string who = MpRowName(slot);   // "Copy N", or a cloned player's name
        if (!MpPlayerSpot(out var pos, out var rot, out var src))
        {
            MpStageLog($"move {who}: your position isn't readable (not in the world?)");
            MpFail("ms.err.move", who);
            return;
        }
        Vector3? before = MpModelPos(d.Model);
        try
        {
            ApCall(d.Model, "SetAttrGoPosition", pos);
            ApCall(d.Model, "SetAttrGoRotation", rot);
        }
        catch (Exception ex)
        {
            MpStageLog($"move {who}: SetAttrGoPosition/Rotation failed {ApMsg(ex)}");
            MpFail("ms.err.move", who);
            return;
        }
        MpPlaceSetAnchor(MpPlaceOf(d), pos, rot);   // "To me": this spot is the copy's new anchor, offsets zeroed (.Place.cs)
        _plShDirty = true;
        d.LastNorm = -1f;   // frozen: the 10 Hz re-pose sends the held pose once more; playing: the drive sends every tick anyway
        MpClothOnDancer(d, "move here");   // teleported cloth would whip from the old spot — autoreset only (.Cloth.cs)
        Vector3? after = MpModelPos(d.Model);
        MpStageLog($"move {who}: {(before is { } b ? ApF(b) : "?")} -> {(after is { } a ? ApF(a) : "?")} " +
                   $"(target {ApF(pos)} yaw {MpYawDeg(rot).ToString("0.#", CultureInfo.InvariantCulture)} from {src}; " +
                   $"uid {d.Uid}, state {_mpState})");
        _mpErr = "";
        _mpMoveFlash = d;
        _mpMoveFlashAt = MpNow;
        _mpMoveFlashSlot = slot;
        MsFlash(MsFlashKind.Moved, who);   // header + footer "Moved <who> to your spot" ~3 s (MotionStudio.Window.cs)
        MpStatusDirty();
    }

    // Where you stand + which way you face: the entity's local virtual pos/rot (what the game's photo mode uses to bring a
    // member to you), else your model's GO position/rotation.
    private static bool MpPlayerSpot(out Vector3 pos, out Quaternion rot, out string src)
    {
        pos = default; rot = Quaternion.identity; src = "";
        var ent = ApPlayerEntity();
        if (ent == null) return false;
        try
        {
            if (ApCall(ent, "GetLocalAttrVirtualPos") is Vector3 p && ApCall(ent, "GetLocalAttrVirtualRot") is Quaternion q)
            { pos = p; rot = q; src = "entity virtual pos/rot"; return true; }
        }
        catch { }
        try
        {
            var model = ApGet(ent, "Model");
            if (model != null && ApCall(model, "GetAttrGoPosition") is Vector3 p && ApCall(model, "GetAttrGoRotation") is Quaternion q)
            { pos = p; rot = q; src = "your model GO pos/rot"; return true; }
        }
        catch { }
        return false;
    }

    private static Vector3? MpModelPos(object model)
    {
        try { return ApCall(model, "GetAttrGoPosition") is Vector3 p ? p : null; }
        catch { return null; }
    }
}
