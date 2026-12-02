using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — absent-player Lua side, SHARED by the "Clone player" window (MotionStudio.CloneWindow.cs + .Clone.cs)
// and the probe commands (mpfind / mpghost; the model side is MotionStudio.Ghost.cs). Two READ requests to the
// server and nothing else: no chat, no friend request, nothing sent to the target.
//   find   Z.VMMgr.GetVM('friends_main').SearchFriend(searchContent, token) (friends_main_vm.lua:177, the friend window's
//          search) → SearchFriendReply.data = PersonalData{charId, info, socialData}. Names can be DUPLICATE → every match
//          is kept (#i, name, charId, showId = the UID on name cards, profession id + class name, level). ⚠️ SearchFriend
//          is NAME-only server-side (its request has one field, search_content) — a UID finds nothing. So all-digit text
//          (≤ 15 digits) first tries Z.VMMgr.GetVM('social').AsyncGetSocialData(0, uid, token, true) (social_vm.lua:8;
//          isSilent = no error tip; the same by-id lookup as MultiTool's InviteNameResolver) and is accepted only when the
//          reply's basicData.showId == the text → ONE row in the same format. Otherwise (no such player, or digits that are
//          a name) it falls back to the name search. The UID path neither checks nor sets the search CD (reports CD 0).
//          Class name = Z.TableMgr.GetTable('ProfessionSystemTableMgr').GetRow(id,
//          true).Name (condition_helper.lua:454; `true` = no error log for a missing row) — the game's own localized name;
//          C# falls back to "Class <id>". The game's search CD (Z.Global.Chat_RECFriendsListRefreshCD,
//          friends_add_popup_view.lua:105-107) is honoured AND set: friend_main_data's LastSearchTime plus our own copy,
//          so neither we nor the friend window can search inside it. The CD length comes back with the result, so the
//          window can count it down ("Wait N s").
//   fetch  Z.VMMgr.GetVM('social').AsyncGetSocialData(0, charId, token) (mask 0 = all) then
//          Z.ModelManager:GenModelByLuaSocialData(socialData) — the investigation-clue window's recipe
//          (investigation_clue_window_view.lua:928-932). '#i' = match i of the last find (the exact charId Lua holds, so a
//          big id never goes through a C# → Lua number round trip).
//
//   avatar the find also records each match's portrait picks + keeps its socialData (__stPsMsFoundSd) for __stPsMsAvGet(i): the
//          custom photo through snapshot_vm.AsyncGetHttpPortraitIdByAvatarInfo (a CDN picture download from the url in the
//          reply, no game-server request) — MotionStudio.CloneAvatar.cs.
// Lua functions are compiled ONCE into rawset globals (the game's _G.__newindex silently drops plain global writes —
// Lua-Injection-from-CSharp.md §3) and each call is a one-line DoString. Find and fetch park their answers in their OWN
// global strings ("OK …" / "CD …" / "ERR …"), so a search can run while a player's look is fetched; each is polled only
// while pending (nothing otherwise). The window's Add and the probe's mpghost share ONE fetch slot (__stPsMsGhostRes /
// __stPsMsGhostModel) and refuse while it is taken, so they never steal each other's model. The fetch body is
// __stPsMsFetchTo(arg, resGlobal, modelGlobal): a saved line-up PREFETCHES its players' looks (.SongPrefetch.cs) through
// the same function into per-request KEYED globals (__stPsMsPreRes<n> / __stPsMsPreModel<n>, n never reused), so several
// fetches run at once without sharing a slot — still no Lua → C# callback, each answer is polled. AsyncGetSocialData is a
// stateless request/reply with its own cancel token per call (social_vm.lua:8), safe to have several in flight. The
// created model is parked in the model global and read back as the C# object through LuaState.get_Item (tolua hands a
// userdata back as its object), then the global is cleared — we own the model.
internal sealed partial class MotionStudio
{
    private const string MpFindResGlobal = "__stPsMsFindRes", MpFetchResGlobal = "__stPsMsGhostRes";
    private const string MpGhostModelGlobal = "__stPsMsGhostModel", MpGhostLuaFlag = "__stPsMsGhostLua5";   // 3: find rows carry the avatar (CloneAvatar.cs); 4: keyed fetch (__stPsMsFetchTo); 5: UID find
    private const float MpGhostWaitSec = 15f;

    private enum MpFetchOwner { None, Probe, Clone }

    // One search match (cold: built once per search answer, the window's row Funcs read these strings).
    private sealed class MpMatch
    {
        public int Index;            // #i in the last find (1-based) — what a fetch passes back to Lua
        public string Name = "", CharId = "", ShowId = "", ClassName = "";
        public int Prof, Level;
        public string Sub = "";      // "UID <showId> · <class> · Lv <n>"
        // Avatar (MotionStudio.CloneAvatar.cs): avatarInfo fields as searched, the game's own picks for this match
        // (ImgPath = built-in ProfileImageTable / default ModelTable portrait path, DefTex = the snapshot cache's native
        // texture id), Custom = fetch the photo; AvState / AvId = that fetch (parked id, ≤ 0 = fall back).
        public int AvatarId = -1, ModelId, DefTex, AvState, AvId;
        public string Url = "", Version = "", ImgPath = "";
        public bool Custom;
    }

    private readonly List<MpMatch> _mpMatches = new();
    private bool _mpFindPending, _mpFindFromProbe;
    private float _mpFindUntil;
    private MpFetchOwner _mpFetchOwner;
    private float _mpFetchUntil;

    // Single-quoted Lua only (verbatim C# string; '\t' / '\n' are Lua escapes). Every global through rawset. No statement
    // starts with '('.
    private const string MpGhostLuaChunk = @"
local function stPsMsRows(list, cd)
  local tbl = nil
  pcall(function() tbl = Z.TableMgr.GetTable('ProfessionSystemTableMgr') end)
  local out, found, sds = {}, {}, {}
  local snap, svm, swv = Z.VMMgr.GetVM('snapshot'), Z.VMMgr.GetVM('social'), Z.VMMgr.GetVM('switch')
  for _, v in ipairs(list) do
    if v.charId ~= 0 then
      found[#found + 1] = v.charId
      local sd = v.socialData or {}
      sds[#found] = v.socialData
      local av, url, ver, mid, img, dtex, cust = -1, '', '', 0, '', 0, 0
      pcall(function()
        mid = svm.GetModelId(sd) or 0
        local on = swv.CheckFuncSwitch(E.FunctionID.DisplayCustomHeadPhoto)
        local ai = sd.avatarInfo
        if ai then
          av = ai.avatarId or -1
          local pr = ai.profile
          if pr then
            url = tostring(pr.url or '')
            ver = tostring(pr.verify and pr.verify.version or '')
          end
        end
        if ai and av ~= 0 and av ~= 1 then
          img = snap.GetConfigHeadProtrait(av) or ''
        else
          local p = snap.GetInternalHeadPortrait(v.charId, mid)
          if on and type(p) == 'number' then dtex = p
          elseif type(p) == 'string' then img = p
          else img = snap.GetModelHeadPortrait(mid) or '' end
          if img == '' and dtex == 0 then img = snap.GetModelHeadPortrait(mid) or '' end
          if ai and on and url ~= '' then cust = 1 end
        end
      end)
      local b = sd.basicData or {}
      local p = sd.professionData
      local pid = p and p.professionId
      local pname = ''
      if tbl and pid then
        local okr, row = pcall(tbl.GetRow, pid, true)
        if okr and row and row.Name then pname = tostring(row.Name) end
      end
      local name = string.gsub(tostring(b.name), '[\t\n]', ' ')
      out[#out + 1] = table.concat({ tostring(#found), name, tostring(v.charId), tostring(b.showId), tostring(pid),
        (string.gsub(pname, '[\t\n]', ' ')), tostring(b.level), tostring(av), (string.gsub(url, '[\t\n]', '')),
        (string.gsub(ver, '[\t\n]', '')), tostring(mid), (string.gsub(tostring(img), '[\t\n]', '')), tostring(dtex),
        tostring(cust) }, '\t')
    end
  end
  rawset(_G, '__stPsMsFound', found)
  rawset(_G, '__stPsMsFoundSd', sds)
  rawset(_G, '__stPsMsFindRes', 'OK ' .. #found .. ' ' .. string.format('%.1f', cd) ..
    (#out > 0 and ('\n' .. table.concat(out, '\n')) or ''))
end
local function stPsMsByName(q)
  local now = Time.time
  local data = Z.DataMgr.Get('friend_main_data')
  local nextAt = rawget(_G, '__stPsMsFindNext') or 0
  if data and data.GetLastSearchTime then
    local g = data:GetLastSearchTime()
    if g and g > nextAt then nextAt = g end
  end
  if nextAt > now then
    rawset(_G, '__stPsMsFindRes', string.format('CD %.1f', nextAt - now))
    return
  end
  local cd = Z.Global.Chat_RECFriendsListRefreshCD or 10
  rawset(_G, '__stPsMsFindNext', now + cd)
  if data and data.SetLastSearchTime then data:SetLastSearchTime(now + cd) end
  Z.CoroUtil.create_coro_xpcall(function()
    local cs = Z.CancelSource.Rent()
    local ret = Z.VMMgr.GetVM('friends_main').SearchFriend(q, cs:CreateToken())
    cs:Recycle()
    if not ret then rawset(_G, '__stPsMsFindRes', 'ERR no reply') return end
    if ret.errCode ~= 0 then rawset(_G, '__stPsMsFindRes', 'ERR errCode=' .. tostring(ret.errCode)) return end
    stPsMsRows(ret.data or {}, cd)
  end, function(e) rawset(_G, '__stPsMsFindRes', 'ERR ' .. tostring(e)) end)()
end
rawset(_G, '__stPsMsFind', function(q, uid)
  rawset(_G, '__stPsMsFindRes', nil)
  local ok, err = pcall(function()
    if not uid then stPsMsByName(q) return end
    Z.CoroUtil.create_coro_xpcall(function()
      local cs = Z.CancelSource.Rent()
      local sd = nil
      pcall(function() sd = Z.VMMgr.GetVM('social').AsyncGetSocialData(0, uid, cs:CreateToken(), true) end)
      cs:Recycle()
      if sd ~= nil and sd.basicData and sd.basicData.showId == uid then
        stPsMsRows({ { charId = uid, socialData = sd } }, 0)
      else
        stPsMsByName(q)
      end
    end, function(e) rawset(_G, '__stPsMsFindRes', 'ERR ' .. tostring(e)) end)()
  end)
  if not ok then rawset(_G, '__stPsMsFindRes', 'ERR ' .. tostring(err)) end
end)
rawset(_G, '__stPsMsFetchTo', function(arg, rk, mk)
  rawset(_G, rk, nil)
  rawset(_G, mk, nil)
  local ok, err = pcall(function()
    local cid = arg
    if type(arg) == 'string' then
      local f = rawget(_G, '__stPsMsFound')
      cid = f and f[tonumber(string.sub(arg, 2))]
      if not cid then rawset(_G, rk, 'ERR no match ' .. arg .. ' in the last search') return end
    end
    Z.CoroUtil.create_coro_xpcall(function()
      local cs = Z.CancelSource.Rent()
      local sd = Z.VMMgr.GetVM('social').AsyncGetSocialData(0, cid, cs:CreateToken())
      cs:Recycle()
      if not sd then rawset(_G, rk, 'ERR no social data for ' .. tostring(cid)) return end
      local m = Z.ModelManager:GenModelByLuaSocialData(sd)
      if not m then rawset(_G, rk, 'ERR GenModelByLuaSocialData returned nil') return end
      rawset(_G, mk, m)
      local b = sd.basicData or {}
      local p = sd.professionData
      rawset(_G, rk, 'OK name=' .. tostring(b.name) .. ' charId=' .. tostring(cid) .. ' showId=' ..
        tostring(b.showId) .. ' profession=' .. tostring(p and p.professionId))
    end, function(e) rawset(_G, rk, 'ERR ' .. tostring(e)) end)()
  end)
  if not ok then rawset(_G, rk, 'ERR ' .. tostring(err)) end
end)
rawset(_G, '__stPsMsGhost', function(arg)
  rawget(_G, '__stPsMsFetchTo')(arg, '__stPsMsGhostRes', '__stPsMsGhostModel')
end)
rawset(_G, '__stPsMsAvGet', function(i)
  local sds, f = rawget(_G, '__stPsMsFoundSd'), rawget(_G, '__stPsMsFound')
  local key = '__stPsMsAv' .. tostring(i)
  local sd, cid = sds and sds[i], f and f[i]
  rawset(_G, key, nil)   -- a previous search's answer for the same #i must not be read as this one
  if not sd or not cid then rawset(_G, key, '0') return end
  Z.CoroUtil.create_coro_xpcall(function()
    Z.VMMgr.GetVM('snapshot').AsyncGetHttpPortraitIdByAvatarInfo(cid, sd, function(c, id)
      if rawget(_G, '__stPsMsFoundSd') == sds then rawset(_G, key, tostring(id or 0)) end
    end)
  end, function(e) if rawget(_G, '__stPsMsFoundSd') == sds then rawset(_G, key, '0') end end)()
end)
rawset(_G, '__stPsMsGhostLua5', true)
";

    // Compile the functions once (again after a Lua reset drops them).
    private bool MpGhostLuaReady()
    {
        var lua = _services.Lua;
        if (!lua.Ready) { ApLine("[MpGhost] Lua not ready (log in first)"); return false; }
        if (lua.TryReadGlobalBool(MpGhostLuaFlag, out bool have) && have) return true;
        lua.DoString(MpGhostLuaChunk);
        if (lua.TryReadGlobalBool(MpGhostLuaFlag, out have) && have) return true;
        ApLine("[MpGhost] Lua chunk didn't define its functions (compile error?)");
        return false;
    }

    // ── find (window Search and probe mpfind) ─────────────────────────────────────────────────────────────────────
    private bool MpFindStart(string q, bool fromProbe)
    {
        if (_mpFindPending || !MpGhostLuaReady()) return false;
        // All digits (≤ 15, so < 2^53 and exact as a Lua number) → also pass it as a UID: Lua tries the by-id lookup
        // first and only falls back to the name search when it isn't one (see the header).
        bool uid = q.Length is > 0 and <= 15 && q.TrimStart('0').Length > 0;
        foreach (char c in q) if (c < '0' || c > '9') { uid = false; break; }
        _services.Lua.DoString("__stPsMsFind('" + MpLuaEsc(q) + "'" + (uid ? "," + q.TrimStart('0') : "") + ")");
        _mpFindPending = true;
        _mpFindFromProbe = fromProbe;
        _mpFindUntil = MpNow + MpGhostWaitSec;
        return true;
    }

    // ── fetch (window Add and probe mpghost) ──────────────────────────────────────────────────────────────────────
    // arg = a Lua literal: '#i' (match i of the last find) or a charId number.
    private bool MpFetchStart(string luaArg, MpFetchOwner owner)
    {
        if (_mpFetchOwner != MpFetchOwner.None || !MpGhostLuaReady()) return false;
        _services.Lua.DoString("__stPsMsGhost(" + luaArg + ")");
        _mpFetchOwner = owner;
        _mpFetchUntil = MpNow + MpGhostWaitSec;
        return true;
    }

    // Keyed fetch (a saved line-up's prefetch, .SongPrefetch.cs): charId = plain digits (SongRestore checks it), the two
    // global names are ours. Doesn't touch the shared slot above.
    private bool MpFetchToStart(string charId, string resGlobal, string modelGlobal)
    {
        if (!MpGhostLuaReady()) return false;
        _services.Lua.DoString("__stPsMsFetchTo(" + charId + ",'" + resGlobal + "','" + modelGlobal + "')");
        return true;
    }

    // ── poll (only while a request is pending): find on the 4 Hz engine poll, the fetch on the add chain's poll ──
    // (MotionStudio.FastPoll.cs — 30 Hz from the frame hook while an add is in flight, else the 4 Hz poll).
    private void MpFindPoll()
    {
        bool probe = _mpFindFromProbe;
        if (!MpTakeResult(MpFindResGlobal, _mpFindUntil, out var res)) return;
        _mpFindPending = false;
        if (res == null)
        {
            if (probe) ApLine($"[MpGhost] find: no answer after {MpGhostWaitSec:0} s");
            MpcSearchDone(MpcFind.Error, 0f);
            return;
        }
        if (res.StartsWith("CD ", StringComparison.Ordinal))
        {
            float.TryParse(res.AsSpan(3), NumberStyles.Float, CultureInfo.InvariantCulture, out var left);
            if (probe) ApLine($"[MpGhost] find: the game's friend-search cooldown is running — wait {res.Substring(3)} s");
            MpcSearchDone(MpcFind.Cooldown, left);
            return;
        }
        if (!res.StartsWith("OK", StringComparison.Ordinal))
        {
            if (probe) ApLine("[MpGhost] find: " + res);
            else MpStageLog("search: " + res);
            MpcSearchDone(MpcFind.Error, 0f);
            return;
        }
        var lines = res.Split('\n');
        var head = lines[0].Split(' ');
        float cd = head.Length > 2 && float.TryParse(head[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? c : 0f;
        _mpMatches.Clear();
        for (int i = 1; i < lines.Length; i++)
        {
            var f = lines[i].Split('\t');
            if (f.Length < 7) continue;
            var m = new MpMatch
            {
                Index = MpInt(f[0]), Name = f[1] == "nil" ? "?" : f[1], CharId = f[2], ShowId = f[3] == "nil" ? f[2] : f[3],
                Prof = MpInt(f[4]), ClassName = f[5], Level = MpInt(f[6]),
            };
            if (f.Length >= 14)
            {
                m.AvatarId = MpInt(f[7]); m.Url = f[8]; m.Version = f[9]; m.ModelId = MpInt(f[10]);
                m.ImgPath = f[11] == "nil" ? "" : f[11]; m.DefTex = MpInt(f[12]); m.Custom = f[13] == "1";
            }
            if (m.ClassName.Length == 0) m.ClassName = "Class " + (m.Prof > 0 ? m.Prof.ToString(CultureInfo.InvariantCulture) : "?");
            m.Sub = $"UID {m.ShowId} · {m.ClassName} · Lv {m.Level.ToString(CultureInfo.InvariantCulture)}";
            _mpMatches.Add(m);
            if (probe)
                ApLine($"[MpGhost] find: #{m.Index} name={m.Name} charId={m.CharId} showId={m.ShowId} " +
                       $"profession={m.Prof} ({m.ClassName}) level={m.Level}");
        }
        if (probe) ApLine($"[MpGhost] find: {_mpMatches.Count} match(es); search CD {cd:0.#} s");
        MpcSearchDone(_mpMatches.Count > 0 ? MpcFind.Found : MpcFind.NoneFound, cd);
    }

    private void MpFetchPoll()
    {
        var owner = _mpFetchOwner;
        if (!MpTakeResult(MpFetchResGlobal, _mpFetchUntil, out var res)) return;
        _mpFetchOwner = MpFetchOwner.None;
        bool ok = res != null && res.StartsWith("OK", StringComparison.Ordinal);
        object? model = null;
        string err = res ?? $"no answer after {MpGhostWaitSec:0} s";
        if (ok)
        {
            model = MpTakeLuaModel(MpGhostModelGlobal, out var why);
            if (model == null) { ok = false; err = why; }
        }
        if (owner == MpFetchOwner.Probe)
        {
            ApLine("[MpGhost] ghost: " + (ok ? res : err));
            if (model != null) MpGhostTake(model);
        }
        else MpCloneFetched(model, ok ? res! : err);   // MotionStudio.Clone.cs (recycles the model if it's no longer wanted)
    }

    // A parked result string: true + the text once it is there, true + null after `until` (timed out), false = keep waiting.
    private bool MpTakeResult(string global, float until, out string? res)
    {
        res = null;
        string got;
        try { got = _services.Lua.ReadGlobalString(global) ?? ""; }
        catch (Exception ex) { res = "ERR result read failed " + ApMsg(ex); return true; }
        if (got.Length == 0) return MpNow >= until;
        try { _services.Lua.DoString("rawset(_G,'" + global + "',nil)"); } catch { }
        res = got;
        return true;
    }

    // The parked model global (__stPsMsGhostModel or a prefetch's keyed one) → the ZModel (cleared in Lua: we own it now).
    private object? MpTakeLuaModel(string global, out string why)
    {
        why = "";
        object? obj;
        try { obj = MpLuaGlobalObject(global); }
        catch (Exception ex) { why = "model read failed " + ApMsg(ex); return null; }
        try { _services.Lua.DoString("rawset(_G,'" + global + "',nil)"); } catch { }
        if (obj == null) { why = global + " read back nil (LuaState.get_Item)"; return null; }
        var model = ApCastIfRuntime(obj, "Panda.ZGame.ZModel");
        if (model == null) why = $"the parked value is a {ApRtType(obj)}, not a ZModel";
        MsMadeAdd(model, MpGhostLuaKind, "social-data model");   // model registry (MotionStudio.Made.cs)
        return model;
    }

    private static int MpInt(string s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v
        : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (int)d : 0;

    // Lua single-quoted string body: backslash / quote escaped, line breaks and other control chars as \ddd.
    private static string MpLuaEsc(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            if (c == '\\' || c == '\'') sb.Append('\\').Append(c);
            else if (c < 0x20) sb.Append('\\').Append(((int)c).ToString("000", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    // A Lua global as its C# object: LuaState.mainState.get_Item(string) (dump.cs LuaState; ILua has no object read).
    // For a userdata tolua hands back the wrapped object (here the ZModel) typed as Il2CppSystem.Object.
    private static MethodInfo? _mpLuaGetItem;

    private static object? MpLuaGlobalObject(string key)
    {
        var t = StellarInterop.FindType("LuaInterface.LuaState");
        if (t == null) return null;
        const BindingFlags st = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
        var main = t.GetProperty("mainState", st)?.GetValue(null) ?? t.GetField("mainState", st)?.GetValue(null);
        if (main == null) return null;
        if (_mpLuaGetItem == null)
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "get_Item" || m.IsGenericMethod) continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(string)) { _mpLuaGetItem = m; break; }
            }
        return _mpLuaGetItem?.Invoke(main, new object[] { key });
    }
}
