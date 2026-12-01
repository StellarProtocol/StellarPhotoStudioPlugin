using System;
using System.Globalization;
using System.Reflection;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Clone player" MATCHES row avatars (addendum "CLONE PLAYER avatars", motion-player-APPROVED.md, user-approved 2026-11-18):
// a 36×36 portrait (radius 8, no avatar frame) at the start of each row; a pulsing neutral tile while it loads.
//
// Source = the game's own player-portrait recipe (common_player_portrait_item_mgr.lua setHeadImageBySocialData), run in
// the search Lua (MotionStudio.GhostLua.cs) on the match's socialData from the search reply:
//   avatarInfo.avatarId not 0/1 → built-in ProfileImageTable[id].Image (snapshot_vm.GetConfigHeadProtrait) = ImgPath;
//   avatarId 0/1 (custom photo) → the default first: GetInternalHeadPortrait(charId, modelId) — a native texture id from
//     the snapshot cache (DefTex, only while switch DisplayCustomHeadPhoto is on) or ModelTable[modelId].Image (ImgPath) —
//     then, if the switch is on and the profile has a url, the photo: AsyncGetHttpPortraitIdByAvatarInfo(charId, socialData,
//     cb) (a CDN picture download, NOT AsyncGetHttpPortraitId, which asks the game server). The callback is a LUA function
//     that parks the id in __stPsMsAv<i> (never a Lua→C# delegate); C# reads it back at ≤ 10 Hz. id ≤ 0 (the game's 60 s
//     per-char gate, a missing url, an error) → the default portrait.
//   no avatarInfo → ModelTable[modelId].Image.
// Paths load through IGameAssets.LoadByPath (null while loading, with an atlas UV); native ids through
// NativeTextureManager (Panda.Utility.Native, ZSingleton → FlattenHierarchy) .Get(int).MainTexture (IL2CPP fields =
// properties). Only rows ON SCREEN start a photo fetch. The texture is never kept across a rebind: each pool row caches it
// only for the match it shows, re-resolved when the row shows another match (the snapshot cache owns and may replace it).
// Resolution is cold and throttled (a row retries ~4×/s while empty; Lua reads ≤ 10 Hz for all rows) — the per-frame
// texture Func returns the row's cached handle.
//   mpavatar   probe: per match avatarId, url, version, model, path, default tex, parked id, MainTexture, FilePath
internal sealed partial class MotionStudio
{
    private const float MpcAvatar = 36f, MpcAvatarRetry = 0.25f, MpcAvatarPoll = 0.1f;

    private readonly MpMatch?[] _mpcAvFor = new MpMatch?[MpcPool];
    private readonly object?[] _mpcAvTex = new object?[MpcPool];
    private readonly UvRect[] _mpcAvUv = new UvRect[MpcPool];
    private readonly float[] _mpcAvNext = new float[MpcPool];
    private float _mpcAvPollNext;

    private static MethodInfo? _mpNtGet;
    private static PropertyInfo? _mpNtMain;
    private static bool _mpNtTried;

    // Per frame (GameTextureElement pulls it): the cached handle; a cold, throttled resolve while it is empty.
    private object? MpcAvatarTex(int i)
    {
        var m = MpcRowAt(i);
        if (m != _mpcAvFor[i]) { _mpcAvFor[i] = m; _mpcAvTex[i] = null; _mpcAvNext[i] = 0f; }   // rebind: drop it
        if (m == null) return null;
        if (_mpcAvTex[i] != null || MpNow < _mpcAvNext[i]) return _mpcAvTex[i];
        _mpcAvNext[i] = MpNow + MpcAvatarRetry;
        try { _mpcAvTex[i] = MpcAvatarResolve(m, out _mpcAvUv[i]); }
        catch (Exception ex) { _mpcAvTex[i] = null; MpStageLog($"avatar {m.Name}: {ApMsg(ex)}"); _mpcAvNext[i] = MpNow + 5f; }
        return _mpcAvTex[i];
    }

    private UvRect MpcAvatarUv(int i) => _mpcAvTex[i] != null ? _mpcAvUv[i] : new UvRect(0f, 0f, 1f, 1f);

    private object? MpcAvatarResolve(MpMatch m, out UvRect uv)
    {
        uv = new UvRect(0f, 0f, 1f, 1f);
        if (m.Custom)
        {
            if (m.AvState == 0)   // first time on screen: start the photo fetch
            {
                if (!MpGhostLuaReady()) return null;
                _services.Lua.DoString("__stPsMsAvGet(" + m.Index.ToString(CultureInfo.InvariantCulture) + ")");
                m.AvState = 1;
                return null;
            }
            if (m.AvState == 1)   // waiting: parked id read back at ≤ 10 Hz across all rows
            {
                if (MpNow < _mpcAvPollNext) return null;
                _mpcAvPollNext = MpNow + MpcAvatarPoll;
                string key = "__stPsMsAv" + m.Index.ToString(CultureInfo.InvariantCulture);
                var got = _services.Lua.ReadGlobalString(key) ?? "";
                if (got.Length == 0) return null;
                m.AvId = MpInt(got);
                m.AvState = 2;
            }
            if (m.AvId > 0) return MpNativeTexture(m.AvId, out _);   // the photo (null = not ready yet: retried)
        }
        if (m.DefTex > 0 && MpNativeTexture(m.DefTex, out _) is { } def) return def;
        return m.ImgPath.Length > 0 ? _services.GameAssets.LoadByPath(m.ImgPath, out uv) : null;
    }

    // NativeTextureManager.Instance.Get(id) → (MainTexture, FilePath). Reflection bound once; cold (resolve / probe only).
    private static object? MpNativeTexture(int id, out string filePath)
    {
        filePath = "";
        var mgr = ApSingleton("Panda.Utility.Native.NativeTextureManager");
        if (mgr == null) return null;
        if (!_mpNtTried)
        {
            _mpNtTried = true;
            for (var t = mgr.GetType(); t != null && _mpNtGet == null; t = t.BaseType)
                foreach (var mi in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    if (mi.Name == "Get" && mi.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(int)) { _mpNtGet = mi; break; }
        }
        if (_mpNtGet == null) return null;
        var nt = _mpNtGet.Invoke(mgr, new object[] { id });
        if (nt == null) return null;
        _mpNtMain ??= nt.GetType().GetProperty("MainTexture", BindingFlags.Public | BindingFlags.Instance);
        filePath = ApGet(nt, "FilePath") as string ?? "";
        var tex = _mpNtMain?.GetValue(nt);
        return tex is UnityEngine.Object uo && uo == null ? null : tex;   // a destroyed Unity object reads as == null
    }

    // Loading = a neutral tile breathing over ~1.6 s; loaded = no fill (the portrait covers the box).
    private ColorRgba MpcAvatarFill(int i)
    {
        if (_mpcAvTex[i] != null) return Transparent;
        float a = 0.10f + 0.08f * (0.5f + 0.5f * MathF.Sin(MpNow * 4f));
        return Over(Menu.MenuMuted with { A = a }, TileColor());
    }

    private HudElement MpcAvatarCell(int i) => new CellElement(new BubbleElement(
        new GameTextureElement(() => MpcAvatarTex(i), (int)MpcAvatar, (int)MpcAvatar, () => MpcAvatarUv(i)) { CornerRadius = 8 })
        {
            FillColorFn = () => MpcAvatarFill(i), CornerRadius = 8f, PaddingX = 0f, PaddingY = 0f,
        }, Width: MpcAvatar);
}
