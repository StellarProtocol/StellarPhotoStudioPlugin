using System;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stellar.PhotoStudio;

// Motion Studio — Maestro Link sync (DEVELOPER MODE ONLY; prototype _scratch\prototypes\ms-link-devmode.html option A,
// approved 2026-12-02). Ported from the Experiment Motion Player's LINK row (approved 2026-11-27, validated in game
// 11-27 "works perfectly"; Experiment fix/raid-perf Plugin.MotionPlayer.Link*.cs). Motion Studio joins a Maestro Link
// room BY ITSELF, as its own member with no instrument, and starts the dance at the room's start instant. Maestro and
// the Link website / server are untouched; the binding contract is Standalone\MaestroLinkWeb\docs\protocol.md (game
// client WebSocket §2).
//
//   This file  session: join / leave, the message switch, acks, ClientStatus, the game server clock.
//   .LinkSync  what a room play / pause / seek / stop does to the dance (start instant, re-anchor, song over).
//   .LinkUi    Developer Mode gate, the PLAY-panel LINK row, the header status lines + the DEV chip.
//   MsLinkClient.cs  the background WebSocket (copy of Maestro's LinkClient).
//
// Member identity: its OWN clientId ("c-<guid>", persisted per character under motionstudio_link_client_id.<name> —
// distinct from Maestro's `link_client_id.*` and from the Experiment copy's config file), so a Maestro connection of the
// same character is never `replaced`; name "<character> (Dance)". We never have a part: `prepare` / `play` are acked ok
// at once, `settings` ok (it never equips, §7.7), `equip` failed — the dance never equips or touches an instrument /
// band Lua API.
//
// Threads: the socket lives on a background task and only queues events; EVERYTHING here runs on the main thread from
// Motion Studio's 10 Hz tick (MpLkTick). The one per-frame piece is the start-instant check while a start is pending
// (.LinkSync.cs, on the shared CameraManager.LateUpdate hook). Status JSON is built only on a state change or once a second.
// Developer Mode off: nothing here runs (no socket; the tick returns on one null check).
internal sealed partial class MotionStudio
{
    private enum MlPhase { Off, Connecting, Linked }

    private const string MlServerDefault = "wss://maestro.stellarresonance.app/api/ws/client";
    private const string MlCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string MlCodeCfgKey = "motionstudio_link_code", MlIdCfgPrefix = "motionstudio_link_client_id.";
    private const string MlClockGlobal = "__stPsMsLinkClk";
    private const float  MlClockEvery = 5f, MlStatusEvery = 1f;

    private MlPhase _mlPhase;
    private MsLinkClient? _ml;
    private bool   _mlOnline;           // socket open AND welcomed (false while reconnecting)
    private string _mlCode = "";        // code box (sanitized; persisted on a successful welcome)
    private string _mlErrKey = "";      // Caution line after error / closed (catalog key, "" = none); cleared by the next Join

    // Game server clock (as Maestro's Plugin.Link.Clock.cs): every Link time is Lua Z.ServerTime:GetServerTime(). The
    // framework's CombatSnapshot.ServerNowMs is the PC clock (Server-Clock-and-Ping-HUD.md), so we keep its smooth
    // per-frame value plus a correction sampled back-to-back in one frame; latest good sample wins (no smoothing, Rule
    // 12). Refreshed on welcome, on every room play and every 5 s while linked. NEVER reflect into ZServerTime.
    private long  _mlClockCorr;
    private float _mlNextClock, _mlNextStatus;

    // ClientStatus change detection: state (0 idle · 1 countin · 2 playing) + song id; json-quoted id cached per song.
    private int _mlSentState = -1;
    private string? _mlSentSong;
    private string _mlSongJson = "null";
    private string? _mlSongJsonFor;

    private bool MlLinked => _mlPhase == MlPhase.Linked;

    private void InitMsLink()
    {
        _mlCode = MlSanitize(_cfg.Get<string>(MlCodeCfgKey, "") ?? "");
        int off = _cfg.Get<int>(MlOffsetCfgKey, 0);
        _mlOffsetMs = Math.Clamp(off, -MlOffsetMax, MlOffsetMax);
        InitMsDevMode();   // Developer Mode gate (.LinkUi.cs)
    }

    private void DisposeMsLink()
    {
        DisposeMsDevMode();
        MpLkFrameOff();
        if (_mlPhase != MlPhase.Off) MpLkEnd("", showBack: false);
    }

    // Logout (phase is still World): close the socket now — the 10 Hz tick is the only thing that would otherwise.
    private void MpLkLogout()
    {
        if (_mlPhase != MlPhase.Off) MpLkEnd("", showBack: false);
        _mlErrKey = "";
    }

    // ── join / leave ──────────────────────────────────────────────────────────────────────────────────────────────
    private static string MlSanitize(string s)
    {
        var sb = new StringBuilder(6);
        foreach (var ch in (s ?? "").ToUpperInvariant())
            if (MlCodeAlphabet.IndexOf(ch) >= 0 && sb.Length < 6) sb.Append(ch);
        return sb.ToString();
    }

    private bool MlCanJoin => _msDev && _mlPhase == MlPhase.Off && _mlCode.Length == 6;

    private void MpLkJoin()
    {
        if (!MlCanJoin) return;
        _mlErrKey = "";
        var name = _services.PlayerState.Name ?? "";
        string hello = JsonSerializer.Serialize(new
        {
            t = "hello", proto = 1, code = _mlCode, clientId = MlClientId(name),
            name = (name.Length > 0 ? name : "Player") + " (Dance)", pluginVersion = MlPluginVersion(),
        });
        var uri = MlServerUri();
        _mlPhase = MlPhase.Connecting;
        _mlOnline = false;
        _mlSentState = -1;
        _ml = new MsLinkClient(uri, hello);
        _ml.Start();
        MpStatusDirty();
        _services.Log.Info($"[MotionStudio] link: joining {_mlCode} via {uri}");
    }

    private void MpLkLeaveClick()
    {
        if (_mlPhase == MlPhase.Off) return;
        MpLkEnd("", showBack: true);
    }

    // Same rule as Maestro: the server is built in; the MAESTRO_LINK_SERVER env var (ws:// or wss://) is a dev override.
    private static Uri MlServerUri()
    {
        var env = Environment.GetEnvironmentVariable("MAESTRO_LINK_SERVER");
        if (!string.IsNullOrWhiteSpace(env) && Uri.TryCreate(env.Trim(), UriKind.Absolute, out var o)
            && (o.Scheme == "ws" || o.Scheme == "wss")) return o;
        return new Uri(MlServerDefault);
    }

    // Stable per game install + character (protocol §2), under OUR key — never Maestro's, or one would replace the other.
    private string MlClientId(string name)
    {
        string key = MlIdCfgPrefix + (name.Length > 0 ? name : "_");
        var id = _cfg.Get<string>(key, "") ?? "";
        if (id.Length == 0) { id = "c-" + Guid.NewGuid().ToString("N"); _cfg.Set<string>(key, id); _cfg.Save(); }
        return id;
    }

    private static string MlPluginVersion()
    {
        var v = typeof(MotionStudio).Assembly.GetName().Version;
        return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    // Leave (Leave pill, server error / closed, logout, Developer Mode off, dispose). Non-blocking close
    // (MsLinkClient.Dispose); dropping the client drops its inbox too. A room-driven dance stops and the window comes back
    // (showBack) — a LOCAL dance is kept. errKey = the header's Caution line ("" = none).
    private void MpLkEnd(string errKey, bool showBack)
    {
        var c = _ml; _ml = null;
        try { c?.Dispose(); } catch { }
        _mlPhase = MlPhase.Off;
        _mlOnline = false;
        _mlErrKey = errKey;
        try { MpLkStopDance(showBack); } catch (Exception ex) { _services.Log.Warning($"[MotionStudio] link: stop on leave: {ex.Message}"); }
        MpLkResetSong();
        MpStatusDirty();
        _services.Log.Info($"[MotionStudio] link: left ({(errKey.Length > 0 ? errKey : "by us")})");
    }

    // Header lines for a fatal `error` / `closed` (spec: "Room code not found · check the code" / closed / kicked).
    private static string MlErrorKey(string code) => code switch
    {
        "room_not_found" or "room_closed" => "ms.link.err.notFound",
        "room_full"                       => "ms.link.err.full",
        "proto_mismatch" or "bad_request" => "ms.link.err.version",
        _                                 => "ms.link.err.unreachable",
    };

    private static string MlClosedKey(string reason) => reason switch
    {
        "kicked"   => "ms.link.closed.kicked",
        "expired"  => "ms.link.closed.expired",
        "replaced" => "ms.link.closed.replaced",
        _          => "ms.link.closed.room",
    };

    // ── 10 Hz tick (MpTickFn, before its idle early-return) ───────────────────────────────────────────────────────
    private void MpLkTick()
    {
        if (_ml == null) return;
        try
        {
            while (_ml != null && _ml.Inbox.TryDequeue(out var ev)) MpLkEvent(ev);
            if (_ml == null || !MlLinked) return;
            float now = MpNow;
            if (now >= _mlNextClock) MlRefreshClock();
            MpLkSyncTick();   // song over, drift re-anchor (.LinkSync.cs)
            int st = MlStateCode();
            string? song = _mlSong?.SongId;
            if (now >= _mlNextStatus || st != _mlSentState || song != _mlSentSong) MlSendStatus(st, song);
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] link tick: {ex.Message}"); }
    }

    private void MpLkEvent(MsLinkClient.Event ev)
    {
        switch (ev.Kind)
        {
            case MsLinkClient.Kind.Opened: break;
            case MsLinkClient.Kind.Dropped:
                if (_mlOnline) _services.Log.Info($"[MotionStudio] link: dropped ({ev.Text}) — reconnecting");
                _mlOnline = false; MpStatusDirty(); break;
            case MsLinkClient.Kind.Fatal: MpLkEnd(MlErrorKey(ev.Text), showBack: true); break;
            case MsLinkClient.Kind.Message:
                try { using var doc = JsonDocument.Parse(ev.Text); MpLkMessage(doc.RootElement); }
                catch (Exception ex) { _services.Log.Warning($"[MotionStudio] link: bad message: {ex.Message}"); }
                break;
        }
    }

    private void MpLkMessage(JsonElement m)
    {
        switch (MlStr(m, "t") ?? "")
        {
            case "welcome":  MpLkWelcome(m); break;
            case "error":    MpLkEnd(MlErrorKey(MlStr(m, "code") ?? ""), showBack: true); break;
            case "closed":   MpLkEnd(MlClosedKey(MlStr(m, "reason") ?? ""), showBack: true); break;
            case "settings": MlAck("settings", null, true, null); break;   // never equips (§7.7) → ok at once
            case "prepare":  MlAck("prepare", MlStr(m, "songId"), true, null); break;   // no part: nothing to download
            case "play":
                if (MlParseSong(m) is { } s) { MlRefreshClock(); MpLkOnPlay(s); MlAck("play", s.SongId, true, null); }
                break;
            case "stop":     // scope "part" never concerns us (we hold no stem); room (or missing) = stop / pause
                if (MlStr(m, "scope") != "part") MpLkOnRoomStop(MlBool(m, "paused"), MlInt(m, "positionMs"));
                break;
            case "equip":    MlAck("equip", null, false, "equip_failed"); break;   // the dancer member never equips
            case "next":     _mlHasNext = m.TryGetProperty("title", out var nt) && nt.ValueKind == JsonValueKind.String; break;
        }
    }

    private void MpLkWelcome(JsonElement m)
    {
        bool first = _mlPhase != MlPhase.Linked;
        _mlOnline = true;
        _mlSentState = -1;   // status right away
        MlRefreshClock();
        if (first)
        {
            _mlPhase = MlPhase.Linked;
            _cfg.Set<string>(MlCodeCfgKey, _mlCode); _cfg.Save();
            _services.Log.Info($"[MotionStudio] link: linked to {_mlCode} (player {MlStr(m, "playerId")})");
        }
        else _services.Log.Info("[MotionStudio] link: reconnected");
        // welcome.song = the running song (the only rejoin message); welcome.paused while the room is paused; neither on
        // a RE-connect = the room stopped while we were away.
        if (m.TryGetProperty("song", out var sg) && MlParseSong(sg) is { } song) MpLkOnPlay(song);
        else if (m.TryGetProperty("paused", out var pz) && MlParseSong(pz) is { } ps) MpLkWelcomePaused(ps, MlInt(pz, "positionMs"));
        else if (!first && _mlSong != null) MpLkOnRoomStop(false, 0);
        MpStatusDirty();
    }

    // ── status (protocol §2 ClientStatus) / acks ──────────────────────────────────────────────────────────────────
    private static readonly string[] MlStateNames = { "idle", "countin", "playing" };

    private void MlSendStatus(int st, string? song)
    {
        _mlNextStatus = MpNow + MlStatusEvery;
        _mlSentState = st; _mlSentSong = song;
        if (_ml == null || !_mlOnline) return;
        if (song != _mlSongJsonFor) { _mlSongJsonFor = song; _mlSongJson = song == null ? "null" : JsonSerializer.Serialize(song); }
        var inv = CultureInfo.InvariantCulture;
        _ml.Send("{\"t\":\"status\",\"serverNowMs\":" + Math.Max(0L, MlNow()).ToString(inv) +
                 ",\"state\":\"" + MlStateNames[st] + "\",\"instrumentId\":0,\"toneId\":null,\"bandViewOpen\":false," +
                 "\"bufferedMode\":true,\"songId\":" + _mlSongJson + ",\"positionMs\":" + MlRoomPosMs().ToString(inv) +
                 ",\"warnings\":[]}");
    }

    private void MlAck(string of, string? songId, bool ok, string? error)
        => _ml?.Send(JsonSerializer.Serialize(new { t = "ack", of, songId, ok, error }));

    // ── clock ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private long MlNow()
    {
        long fw = _services.CombatSnapshot.ServerNowMs;
        return fw > 0 ? fw + _mlClockCorr : 0;
    }

    // Global nil'd first inside the pcall so a failed call can't leave a stale value; a failed read keeps the old one.
    private void MlRefreshClock()
    {
        _mlNextClock = MpNow + MlClockEvery;
        try
        {
            _services.Lua.DoString("pcall(function() rawset(_G,'" + MlClockGlobal + "',nil) rawset(_G,'" + MlClockGlobal +
                                   "', Z.ServerTime:GetServerTime()) end)");
            long fw = _services.CombatSnapshot.ServerNowMs;   // right after the Lua sample — same frame
            if (!_services.Lua.TryReadGlobalNumber(MlClockGlobal, out double lua) || lua <= 0 || fw <= 0) return;
            _mlClockCorr = (long)lua - fw;
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] link: server-clock read: {ex.Message}"); }
    }

    // ── tolerant JSON helpers (missing / null field = not sent) ───────────────────────────────────────────────────
    private static string? MlStr(JsonElement e, string n)
        => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int MlInt(JsonElement e, string n)
        => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l)
            ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) : 0;
    private static long MlLong(JsonElement e, string n)
        => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l) ? l : 0;
    private static bool MlBool(JsonElement e, string n)
        => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;

    // PlaySong (`play`, `welcome.song`) or `welcome.paused` (no T / duration there).
    private static MlSong? MlParseSong(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var id = MlStr(e, "songId");
        if (string.IsNullOrEmpty(id)) return null;
        return new MlSong
        {
            SongId = id, Title = MlStr(e, "title") ?? "", DurationMs = Math.Max(0, MlInt(e, "durationMs")),
            T = MlLong(e, "startAtServerMs"), P = Math.Max(0, MlInt(e, "startPositionMs")),
            HasNext = e.TryGetProperty("next", out var nx) && nx.ValueKind == JsonValueKind.String,
        };
    }
}
