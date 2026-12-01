using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Add monster" data (window = MotionStudio.MonsterWindow.cs): one row per BODY = Bokura.MonsterTableBase rows
// grouped by ModelID (~3.6k rows → ~855 bodies that have a non-empty Name). Row name = the most common Name in the group
// (tie → the name whose lowest monster Id is lowest); "N names" = distinct names; search matches ANY name of the group,
// case-insensitive substring. Sorted by name, then ModelID.
//
// Table read (same route as CooldownBar Plugin.Settings.TableLoad.cs and Death Recap .Tables.cs): static
// MonsterTableBase.GetTable(bool AutoLoad) → ZTable<int, MonsterTableBase>, walked through Values.GetEnumerator()
// (MoveNext / Current, KeyValuePair unwrapped on the first row); Id / Name / ModelID are IL2CPP PROPERTIES. GetTable(false)
// first; if the game hasn't loaded the table yet, GetTable(true) once (the game's own lazy load, user-started).
//
// Performance (Plugin-Performance-Rules.md §1/§7, world-entry-hitch note): built ONCE, lazily, on the first window open —
// never at plugin init. The walk is reflection on game objects, so it stays on the main thread but is TIME-SLICED: a
// 50 ms timer subscribed only while the walk runs advances it by ≤ MpmSliceMs per call (≈ 4–6 calls in all), then
// disposes itself. Filtering runs on search / chip / learned-tag change only, over managed data, without allocation per
// row (IndexOf with OrdinalIgnoreCase on the stored names).
//
// Tags: a fact about the body, learned from the body-chain check on the first Add (MotionStudio.Monster.cs) and
// saved in the config keyed by ModelID ("motionstudio_monster_tags2" = "id:t|id:t…"). Pre-filled with the bodies already
// measured in-game (2026-11-30); a saved value wins over a default.
// Store VERSION 2 (addendum MOVES PARTLY 2026-11-30): "Can't dance" used to mean "no full body chain"; now it means "not one
// moving bone", and the old verdicts can't tell a chain miss from a non-ECS model. So v1 ("motionstudio_monster_tags") is
// imported only while v2 is still empty, keeping its Dances / Beast and DROPPING every Cant — those bodies show "not tried
// yet" and are re-tried on their next Add (a non-ECS one answers at once again, MpMonClassic). v1 is left as it was.
internal sealed partial class MotionStudio
{
    private enum MpmTag : byte { Unknown = 0, Dances = 1, Beast = 2, Cant = 3, Partly = 4 }

    private sealed class MpmBody
    {
        public int ModelId;
        public string Name = "";
        public string Sub = "";              // "Body 1001 · 6 names ·" (built once; the tag follows it)
        public string[] Names = Array.Empty<string>();
    }

    private const string MpmTagsKey = "motionstudio_monster_tags2", MpmTagsKeyV1 = "motionstudio_monster_tags";
    private const float  MpmSliceMs = 4f;

    // 1105 (Heritage Robot) has Hip_J → Partly. 1102 / 1103 (Root_J only per the 11-30 survey) are no longer pre-filled:
    // their first Add measures them (expected Can't dance).
    private static readonly int[] MpmPreDances = { 80046, 1001, 20038, 1106, 33039, 33011, 1012 };
    private static readonly int[] MpmPreBeast  = { 33042, 1023, 33410, 33036 };
    private static readonly int[] MpmPrePartly = { 1105 };

    private readonly Dictionary<int, MpmTag> _mpmTags = new();
    private List<MpmBody>? _mpmAll;                 // null until built
    private readonly List<MpmBody> _mpmView = new(); // the filtered rows the list shows
    private MpmBuild? _mpmBuild;
    private IDisposable? _mpmBuildTick;
    private bool _mpmBuildFailed;
    private int _mpmTried;

    // ── tags ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpmLoadTags()
    {
        foreach (var id in MpmPreDances) _mpmTags[id] = MpmTag.Dances;
        foreach (var id in MpmPreBeast)  _mpmTags[id] = MpmTag.Beast;
        foreach (var id in MpmPrePartly) _mpmTags[id] = MpmTag.Partly;
        string v2 = _cfg.Get<string>(MpmTagsKey, "") ?? "";
        if (v2.Length > 0) MpmParseTags(v2, v1: false);
        else MpmParseTags(_cfg.Get<string>(MpmTagsKeyV1, "") ?? "", v1: true);   // saved as v2 on the next verdict
    }

    // "id:t|id:t…". v1: only Dances / Beast survive (an old Cant is re-tried under the new rule).
    private void MpmParseTags(string s, bool v1)
    {
        foreach (var e in s.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            int c = e.IndexOf(':');
            if (c > 0 && int.TryParse(e.AsSpan(0, c), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) &&
                int.TryParse(e.AsSpan(c + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) &&
                (v1 ? (t is 1 or 2) : (t is >= 1 and <= 4)))
                _mpmTags[id] = (MpmTag)t;
        }
    }

    private MpmTag MpmTagOf(int modelId) => _mpmTags.TryGetValue(modelId, out var t) ? t : MpmTag.Unknown;

    // The body-chain check's verdict for a body (window Add or `mpmon`): remembered + saved when it is new or changed.
    private void MpmLearn(int modelId, MpmTag tag)
    {
        if (modelId <= 0 || tag == MpmTag.Unknown || MpmTagOf(modelId) == tag) return;
        _mpmTags[modelId] = tag;
        var parts = new List<string>(_mpmTags.Count);
        foreach (var kv in _mpmTags)
            parts.Add(kv.Key.ToString(CultureInfo.InvariantCulture) + ":" + ((int)kv.Value).ToString(CultureInfo.InvariantCulture));
        parts.Sort(StringComparer.Ordinal);
        try { _cfg.Set<string>(MpmTagsKey, string.Join("|", parts)); _cfg.Save(); }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] monster tags save: {ex.Message}"); }
        MpmRefilter(keepScroll: true);   // the Dances filter / "N tried" may change
    }

    // ── filter (search / chip / learned tag) ──────────────────────────────────────────────────────────────────────
    private void MpmRefilter(bool keepScroll = false)
    {
        _mpmView.Clear();
        int tried = 0;
        var all = _mpmAll;
        if (all != null)
        {
            string q = _mpmQuery.Trim();
            foreach (var b in all)
            {
                var t = MpmTagOf(b.ModelId);
                if (t != MpmTag.Unknown) tried++;
                if (_mpmDancesOnly && t != MpmTag.Dances && t != MpmTag.Beast && t != MpmTag.Partly) continue;
                if (q.Length > 0 && !MpmMatches(b, q)) continue;
                _mpmView.Add(b);
            }
        }
        _mpmTried = tried;
        if (!keepScroll) _mpmScrollReset = true;
        MpmCountsChanged();   // cached "N match" / header strings (.MonsterWindow.cs)
    }

    private static bool MpmMatches(MpmBody b, string q)
    {
        foreach (var n in b.Names) if (n.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    // ── lazy, time-sliced build ───────────────────────────────────────────────────────────────────────────────────
    private void MpmEnsureBuilt()
    {
        if (_mpmAll != null || _mpmBuild != null) return;
        _mpmBuildFailed = false;
        _mpmBuild = new MpmBuild();
        _mpmBuildTick = _services.Framework.Every(TimeSpan.FromMilliseconds(50), MpmBuildStep);
        MpmBuildStep();   // the first slice now: the table may already be small enough
    }

    private void MpmBuildStep()
    {
        var b = _mpmBuild;
        if (b == null) { MpmBuildStop(); return; }
        bool done;
        try { done = b.Step(Stopwatch.GetTimestamp() + (long)(MpmSliceMs * Stopwatch.Frequency / 1000.0)); }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] monster list: {ex.InnerException?.Message ?? ex.Message}"); done = true; b.Failed = true; }
        if (!done) return;
        MpmBuildStop();
        _mpmBuild = null;
        if (b.Failed || b.Groups.Count == 0)
        {
            _mpmBuildFailed = true;   // the next open tries again
            _services.Log.Warning($"[MotionStudio] monster list unavailable ({b.Why})");
        }
        else
        {
            _mpmAll = b.Finish();
            MsInfo($"[MotionStudio] monster list: {_mpmAll.Count} bodies from {b.Rows} rows in {b.Slices} slices, " +
                               $"{b.WorkMs.ToString("0.0", CultureInfo.InvariantCulture)} ms");
        }
        MpmRefilter();
        MpmUiTick();
    }

    private void MpmBuildStop()
    {
        try { _mpmBuildTick?.Dispose(); } catch { }
        _mpmBuildTick = null;
    }

    private sealed class MpmBuild
    {
        public sealed class Group { public readonly Dictionary<string, (int Count, int MinId)> Names = new(StringComparer.Ordinal); }

        public readonly Dictionary<int, Group> Groups = new();
        public bool Failed;
        public string Why = "";
        public int Rows, Slices;
        private long _ticks;
        public double WorkMs => _ticks * 1000.0 / Stopwatch.Frequency;

        private object? _enum;
        private MethodInfo? _next;
        private PropertyInfo? _cur, _kvValue, _pId, _pName, _pModel;
        private bool _opened, _probed;

        // Rows until the walk ends (true) or the deadline passes (false: resume on the next call). Clock read every 32 rows.
        public bool Step(long deadline)
        {
            long start = Stopwatch.GetTimestamp();
            Slices++;
            try
            {
                if (!_opened) { _opened = true; if (!Open()) { Failed = true; return true; } }
                for (int n = 1; ; n++)
                {
                    if (!(bool)(_next!.Invoke(_enum, null) ?? false)) return true;
                    var item = _cur!.GetValue(_enum);
                    if (item != null)
                    {
                        if (!_probed) { _probed = true; _kvValue = item.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance); }
                        var row = _kvValue != null ? _kvValue.GetValue(item) : item;
                        if (row != null) Row(row);
                    }
                    if ((n & 31) == 0 && Stopwatch.GetTimestamp() >= deadline) return false;
                }
            }
            finally { _ticks += Stopwatch.GetTimestamp() - start; }
        }

        private bool Open()
        {
            var t = StellarInterop.FindType("Bokura.MonsterTableBase") ?? StellarInterop.FindType("MonsterTableBase");
            if (t == null) { Why = "MonsterTableBase not found"; return false; }
            MethodInfo? get = null;
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                if (m.Name == "GetTable" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(bool)) { get = m; break; }
            if (get == null) { Why = "MonsterTableBase.GetTable(bool) not found"; return false; }
            var tbl = get.Invoke(null, new object[] { false }) ?? get.Invoke(null, new object[] { true });
            if (tbl == null) { Why = "GetTable returned null"; return false; }
            var values = tbl.GetType().GetProperty("Values", BindingFlags.Public | BindingFlags.Instance)?.GetValue(tbl) ?? tbl;
            _enum = values.GetType().GetMethod("GetEnumerator", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)?.Invoke(values, null);
            if (_enum == null) { Why = "no enumerator"; return false; }
            var et = _enum.GetType();
            _next = et.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.Instance);
            _cur = et.GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
            if (_next == null || _cur == null) { Why = "enumerator has no MoveNext/Current"; return false; }
            return true;
        }

        private void Row(object row)
        {
            if (_pId == null)
            {
                var rt = row.GetType();   // IL2CPP fields are properties
                _pId    = rt.GetProperty("Id",      BindingFlags.Public | BindingFlags.Instance);
                _pName  = rt.GetProperty("Name",    BindingFlags.Public | BindingFlags.Instance);
                _pModel = rt.GetProperty("ModelID", BindingFlags.Public | BindingFlags.Instance);
                if (_pId == null || _pName == null || _pModel == null) throw new MissingMemberException("MonsterTableBase", "Id/Name/ModelID");
            }
            Rows++;
            if (_pModel!.GetValue(row) is not int model || model <= 0) return;
            if ((_pName!.GetValue(row) as string)?.Trim() is not { Length: > 0 } name) return;
            int id = _pId!.GetValue(row) is int i ? i : int.MaxValue;
            if (!Groups.TryGetValue(model, out var g)) Groups[model] = g = new Group();
            g.Names[name] = g.Names.TryGetValue(name, out var c) ? (c.Count + 1, Math.Min(c.MinId, id)) : (1, id);
        }

        public List<MpmBody> Finish()
        {
            var inv = CultureInfo.InvariantCulture;
            var list = new List<MpmBody>(Groups.Count);
            foreach (var kv in Groups)
            {
                string best = "";
                int bestN = 0, bestId = int.MaxValue;
                var names = new string[kv.Value.Names.Count];
                int k = 0;
                foreach (var nv in kv.Value.Names)
                {
                    names[k++] = nv.Key;
                    if (nv.Value.Count > bestN || (nv.Value.Count == bestN && nv.Value.MinId < bestId))
                    { best = nv.Key; bestN = nv.Value.Count; bestId = nv.Value.MinId; }
                }
                string sub = "Body " + kv.Key.ToString(inv) + (names.Length > 1 ? " · " + names.Length.ToString(inv) + " names" : "") + " ·";
                list.Add(new MpmBody { ModelId = kv.Key, Name = best, Names = names, Sub = sub });
            }
            list.Sort((a, b) =>
            {
                int c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : a.ModelId.CompareTo(b.ModelId);
            });
            return list;
        }
    }
}
