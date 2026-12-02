using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stellar.PhotoStudio.Songs;

// song.json — one per song folder (Loose files: motions\song.json). Schema v1:
// {
//   "version": 1,
//   "files":  [ { "name": "lip/Motion lip.vmd", "size": 410946, "sha1": "…", "kind": "facelip", "tpose": true, "fps": 60,
//                 "mouthOpen": 200, "mouthShift": 4 } ],                 % / 30 fps frames (Motion fixes MOUTH)
//   "music":  { "offset": 0.25 },                                     seconds
//   "camera": { "offset": -0.1, "height": 0, "distance": 0, "side": 0, "zoom": 1.0, "forward": 0, "turn": 0 },
//             s, m, m, m, factor (1 = file fov), m, degrees — forward / turn = the camera base (12-02; older files lack them → 0)
//   "setup":  { "dancers": [ { "dance": FileRef, "layers": [ FileRef, … ],                 by position: You, Copy 1, …
//                              "source": { "kind": "player", "charId": "1239090", "name": "Qeno" },
//                              "place":  { "side": 1.5, "forward": 0, "height": 0, "turn": 90 } }, … ],
//               "camera": { "file": FileRef, "on": true }, "music": { "file": FileRef, "on": true } }
// }   FileRef = { "name", "size", "sha1" }; "kind" / "tpose" / "fps" / "mouthOpen" / "mouthShift" are omitted when default
//     (auto / off / name rule / 100 % / 0) — still version 1: older files simply lack them.
//   source (12-02): WHO the dancer is — kind "you" (row 0) / "copy" (a photo copy of you) / "player" {charId, name} /
//     "monster" {modelId, name}; place = WHERE it stands: Side / Forward / Height (m) / Turn (deg) relative to YOUR spot +
//     facing at save time, re-applied around your spot at load (Place mode anchor math). Both omitted when unknown / at your
//     spot. A setup with NO source on any dancer (written before 12-02) = copies of you, as before (SongRestore.cs).
// Per-file fixes + music / camera offsets + camera tune are written AT ONCE on change (debounced, SongStore); "setup"
// only by Save setup. A file is matched by NAME first (case-insensitive), else by size + content fingerprint — so a
// renamed file keeps its fixes and its place in the setup (the entry takes the new name on the next write).
// Unknown properties are ignored; a newer "version" is still read (best effort). PURE (unit-tested).
internal sealed class SongDoc
{
    public const string FileName = "song.json";
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;
    [JsonPropertyName("files")] public List<SongFileEntry> Files { get; set; } = new();
    [JsonPropertyName("music")] public SongMusic Music { get; set; } = new();
    [JsonPropertyName("camera")] public SongCamera Camera { get; set; } = new();
    [JsonPropertyName("setup")] public SongSetup? Setup { get; set; }

    /// <summary>The entry for a file: by name, else by size + fingerprint (fingerprint "" = not known yet → name only).
    /// A fingerprint hit is renamed to `rel` (renamed file). `present` (the song's current file names): an entry whose
    /// own name is still present is never taken by content (that is a second copy of the file, not a rename).</summary>
    public SongFileEntry? Find(string rel, long size, string fingerprint, ISet<string>? present = null)
    {
        foreach (var e in Files) if (e.Name.Equals(rel, StringComparison.OrdinalIgnoreCase)) return e;
        var hit = FindByContent(size, fingerprint, present);
        if (hit != null) hit.Name = rel;
        return hit;
    }

    public SongFileEntry? FindByContent(long size, string fingerprint, ISet<string>? present = null)
    {
        if (fingerprint.Length == 0) return null;
        foreach (var e in Files)
            if (present?.Contains(e.Name) != true && e.Size == size && e.Sha1.Equals(fingerprint, StringComparison.OrdinalIgnoreCase)) return e;
        return null;
    }

    /// <summary>Find, else add (with what is known about the file now).</summary>
    public SongFileEntry Ensure(string rel, long size, string fingerprint, ISet<string>? present = null)
    {
        var e = Find(rel, size, fingerprint, present);
        if (e == null) Files.Add(e = new SongFileEntry { Name = rel });
        e.Size = size;
        if (fingerprint.Length > 0) e.Sha1 = fingerprint;
        return e;
    }

    /// <summary>Drop file entries that carry nothing (no kind / tpose / fps) — keeps the file small.</summary>
    public void Prune() => Files.RemoveAll(e => e.IsDefault);

    // ── (de)serialisation ───────────────────────────────────────────────────────────────────────────────────────────
    private static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // keep 日本語 names readable
    };

    public string ToJson() => JsonSerializer.Serialize(this, Opt);

    /// <summary>Throws JsonException / InvalidDataException on a corrupt document.</summary>
    public static SongDoc Parse(string json)
    {
        var d = JsonSerializer.Deserialize<SongDoc>(json, Opt) ?? throw new InvalidDataException("empty song.json");
        d.Files ??= new();
        d.Files.RemoveAll(e => e == null || string.IsNullOrEmpty(e.Name));
        d.Music ??= new();
        d.Camera ??= new();
        if (d.Setup != null) { d.Setup.Dancers ??= new(); foreach (var x in d.Setup.Dancers) if (x != null) x.Layers ??= new(); d.Setup.Dancers.RemoveAll(x => x == null); }
        return d;
    }

    // ── load / save (any thread; SongStore calls them) ──────────────────────────────────────────────────────────────
    /// <summary>Missing → a fresh doc. Corrupt → the file is renamed song.json.bad (song.json.bad2 … never overwriting an
    /// earlier one), a fresh doc comes back, and `note` says so. IO failures → fresh doc + note (file left alone).</summary>
    public static SongDoc Load(string path, out string note)
    {
        note = "";
        string json;
        try
        {
            if (!File.Exists(path)) return new SongDoc();
            json = File.ReadAllText(path);
        }
        catch (Exception ex) { note = "read failed: " + ex.Message; return new SongDoc(); }
        try { return Parse(json); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
        {
            string bad = path + ".bad";
            for (int i = 2; File.Exists(bad); i++) bad = path + ".bad" + i;
            try { File.Move(path, bad); note = $"corrupt ({ex.Message}) — kept as {Path.GetFileName(bad)}, starting fresh"; }
            catch (Exception mv) { note = $"corrupt ({ex.Message}) and could not be renamed ({mv.Message}) — not written this session"; return new SongDoc { ReadOnly = true }; }
            return new SongDoc();
        }
    }

    /// <summary>Write via a temp file + replace (a crash mid-write never leaves a half file).</summary>
    public static void Save(string path, string json)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Set when a corrupt song.json could not be moved aside: never written over (SongStore skips it).</summary>
    [JsonIgnore] public bool ReadOnly { get; set; }
}

internal sealed class SongFileEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = "";
    [JsonPropertyName("kind")] public string? Kind { get; set; }      // "dance" | "facelip" | "camera" | "music"; null = by content
    [JsonPropertyName("tpose")] public bool? Tpose { get; set; }      // Motion fixes T-pose fix on (null = off)
    [JsonPropertyName("fps")] public int? Fps { get; set; }           // 30 / 60 override (null = name rule: "60fps" in the name)
    [JsonPropertyName("mouthOpen")] public int? MouthOpen { get; set; }   // MOUTH "Open wider" % (null = 100, as the file says)
    [JsonPropertyName("mouthShift")] public int? MouthShift { get; set; } // MOUTH "Timing" frames, + = later (null = 0)

    [JsonIgnore] public bool IsDefault => Kind == null && Tpose != true && Fps == null && MouthOpen == null && MouthShift == null;
}

internal sealed class SongMusic
{
    [JsonPropertyName("offset")] public double Offset { get; set; }
}

internal sealed class SongCamera
{
    [JsonPropertyName("offset")] public double Offset { get; set; }
    [JsonPropertyName("height")] public double Height { get; set; }
    [JsonPropertyName("distance")] public double Distance { get; set; }
    [JsonPropertyName("side")] public double Side { get; set; }
    [JsonPropertyName("zoom")] public double Zoom { get; set; } = 1.0;
    [JsonPropertyName("forward")] public double Forward { get; set; }
    [JsonPropertyName("turn")] public double Turn { get; set; }
}

internal sealed class SongFileRef
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = "";
}

internal sealed class SongSetupDancer
{
    [JsonPropertyName("dance")] public SongFileRef? Dance { get; set; }
    [JsonPropertyName("layers")] public List<SongFileRef> Layers { get; set; } = new();
    [JsonPropertyName("source")] public SongSource? Source { get; set; }   // null = written before 12-02 (a copy of you)
    [JsonPropertyName("place")] public SongPlace? Place { get; set; }      // null = at your spot, facing your way
}

/// <summary>Who a saved dancer is. Kind: "you" / "copy" / "player" / "monster" (SongRestore.Kinds); unused fields omitted.</summary>
internal sealed class SongSource
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("charId")] public string? CharId { get; set; }   // player: the game's charId as Lua printed it (digits)
    [JsonPropertyName("modelId")] public int? ModelId { get; set; }    // monster: the body's ModelID (Add monster row)
    [JsonPropertyName("name")] public string? Name { get; set; }       // player / monster: the row label (for "Couldn't load …")
}

/// <summary>Where a saved dancer stands, relative to YOUR spot + facing (metres / degrees, Place mode axes).</summary>
internal sealed class SongPlace
{
    [JsonPropertyName("side")] public double Side { get; set; }
    [JsonPropertyName("forward")] public double Forward { get; set; }
    [JsonPropertyName("height")] public double Height { get; set; }
    [JsonPropertyName("turn")] public double Turn { get; set; }
}

internal sealed class SongSetupPick
{
    [JsonPropertyName("file")] public SongFileRef? File { get; set; }
    [JsonPropertyName("on")] public bool On { get; set; }
}

internal sealed class SongSetup
{
    [JsonPropertyName("dancers")] public List<SongSetupDancer> Dancers { get; set; } = new();
    [JsonPropertyName("camera")] public SongSetupPick? Camera { get; set; }
    [JsonPropertyName("music")] public SongSetupPick? Music { get; set; }

    /// <summary>Written with sources (12-02+): Use this song rebuilds the line-up (SongRestore.cs). false = old setup.</summary>
    [JsonIgnore] public bool HasSources => Dancers.Exists(d => d.Source != null);
}
