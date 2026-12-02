using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — "skirt follows legs" (converter side: Vmd/SkirtFollow.cs). Every converted clip also keys the
// root bone of each skirt / coat-tail cloth chain so it swings partway with the nearest thigh; physics then sways around
// a pose that is OUTSIDE the leg instead of inside it (wide MMD stances clipped the cloth through the thigh, 11-18).
//
// Per-dancer rigs (MotionStudio.Rigs.cs): every clip is converted on ONE rig — the dancers sharing it share the
// rig hash — so the chains keyed are that rig's own. (Before 11-30 a clip was converted on YOUR rig for everyone and keyed
// the UNION of every Clone-player rig's chain roots; that union, its rig list and its "+rig hashes" key part are gone —
// the rig hash is now in the key itself.) A stage of only you + photo copies builds the same keys as before.
//
// Cache key: + "|skirt <strength>…" when on, so on/off/strength changes re-convert on the next Play all and the off key
// is exactly the old one. Strength is a manual probe setting (Rule 12), not persisted.
//
// PER-DANCER OVERRIDE (side-by-side comparison probe, 11-18): `mpskirt <slot|all> <strength|off|default>` sets
// MpDancer.Skirt (slot 0 = You, 1..20 = copies). Effective strength = override, else the global on/strength. Play all
// groups dancers by (motion part, effective strength) — the strength is in the cache key — so each motion converts once
// per DISTINCT strength (and rig) in use, 0/off = the plain clip (no skirt curves, the old key). Changing one dancer's
// override re-converts only its own strength. Unused clips are freed by MpTrimCache as before. Overrides live on the dancer object:
// not saved, gone when the copy is removed (packed slots shift, the override travels with its dancer). Per frame: nothing
// — the choice is made once per dancer in MpBeginLoad.
//        · <slot|all> mode fixed|dynamic|default · pivot shared|own · <slot|all> pivot shared|own|default
// DEFAULTS (user-approved 11-18 after a side-by-side compare): strength 0.8 · mode dynamic · pivot own. The probe switches
// below still flip every one of them. PIVOT: shared = every chain rotates about the hip joint so layered rings stay nested;
// own (default) = about each root (the original behaviour) — SkirtFollow.cs SHARED PIVOT. The cache key / clip hash spell
// out strength + mode + pivot explicitly (never "default"), so a changed default can never be served a clip converted
// under the old one.
internal sealed partial class MotionStudio
{
    private const double MpSkirtDefault = 0.8;   // user-approved default 11-18 (was 0.5)

    private bool _mpSkirtOn = true;
    private double _mpSkirtStrength = MpSkirtDefault;

    private bool _mpSkirtDynamic = true;    // global weight mode: true = dynamic (default 11-18, SkirtFollow.cs DYNAMIC), false = fixed
    private bool _mpSkirtOwnPivot = true;   // global pivot: true = each chain about its root (default 11-18), false = shared hip-joint pivot

    // One conversion's skirt setting — what Play all groups dancers by (part of the cache key).
    private readonly record struct MpSkirtSet(double Strength, bool Dynamic, bool Own)
    {
        public bool On => Strength > 0;
    }

    private double MpSkirtStrength => _mpSkirtOn ? _mpSkirtStrength : 0.0;   // the global default
    private MpSkirtSet MpSkirtGlobal => new(MpSkirtStrength, _mpSkirtDynamic, _mpSkirtOwnPivot);

    // A dancer's effective setting: its own overrides (strength / mode independently), else the global ones.
    private MpSkirtSet MpSkirtFor(MpDancer d) =>
        new(d.Skirt >= 0 ? d.Skirt : MpSkirtStrength, d.SkirtMode >= 0 ? d.SkirtMode == 1 : _mpSkirtDynamic,
            d.SkirtPivot >= 0 ? d.SkirtPivot == 1 : _mpSkirtOwnPivot);

    // Cache-key suffix; "" when off → identical keys to a build without skirt follow (mode is irrelevant when off).
    private string MpSkirtKey(MpSkirtSet k)
    {
        if (!k.On) return "";
        return "|skirt " + k.Strength.ToString("R", CultureInfo.InvariantCulture) + (k.Dynamic ? " dyn" : "") + (k.Own ? " own" : "");
    }

    // The job's own rig (MotionStudio.Rigs.cs) is the only one whose chains it keys: no SkirtRigs union.
    private static void MpSkirtJob(ApVmdJob job, MpSkirtSet k)
    {
        job.Skirt = k.On ? k.Strength : 0.0;
        job.SkirtDynamic = k.On && k.Dynamic;
        job.SkirtShared = k.On && !k.Own;
        job.SkirtRigs = null;
    }

    private bool MpSkirtAnyOn()
    {
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Motion: not null } d && MpSkirtFor(d).On) return true;
        return false;
    }

    // Play all (MpBeginLoad), after MpCollectRigs. Main thread, cold.
    private void MpSkirtLogSummary()
    {
        if (MpSkirtAnyOn()) MpStageLog($"skirt: {MpSkirtSummary()}");
    }

    // "You 0.8 fixed shared · Copy 1 off · Copy 2 0.5 dynamic own*" — cold (Play all log, status). * = own override(s).
    private string MpSkirtSummary()
    {
        var sb = new StringBuilder();
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null) continue;
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(MpRowName(i)).Append(' ').Append(MpSkirtText(MpSkirtFor(d)))
              .Append(d.Skirt >= 0 || d.SkirtMode >= 0 || d.SkirtPivot >= 0 ? "*" : "");
        }
        return sb.ToString();
    }

    private static string MpSkirtText(MpSkirtSet k) =>
        k.On ? k.Strength.ToString("0.###", CultureInfo.InvariantCulture) + (k.Dynamic ? " dynamic" : " fixed") + (k.Own ? " own" : " shared")
             : "off";
}
