using System;
using System.Collections.Generic;
using System.IO;
using Stellar.PhotoStudio.Songs;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class SongDocTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ps-song-" + Guid.NewGuid().ToString("N"));
    public SongDocTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private string Json => Path.Combine(_dir, SongDoc.FileName);

    [Fact]
    public void Name_match_wins_over_fingerprint()
    {
        var d = new SongDoc();
        d.Files.Add(new SongFileEntry { Name = "a.vmd", Size = 10, Sha1 = "aa", Tpose = true });
        d.Files.Add(new SongFileEntry { Name = "b.vmd", Size = 20, Sha1 = "bb", Fps = 60 });
        Assert.True(d.Find("A.VMD", 20, "bb")!.Tpose);
    }

    [Fact]
    public void Renamed_file_is_found_by_size_and_fingerprint_and_takes_the_new_name()
    {
        var d = new SongDoc();
        d.Files.Add(new SongFileEntry { Name = "old.vmd", Size = 10, Sha1 = "abc", Tpose = true });
        var e = d.Find("new.vmd", 10, "ABC");
        Assert.NotNull(e);
        Assert.Equal("new.vmd", e!.Name);
        Assert.Null(new SongDoc { Files = { new SongFileEntry { Name = "x", Size = 10, Sha1 = "abc" } } }.Find("y", 11, "abc"));   // size differs
        Assert.Null(d.Find("other.vmd", 10, ""));   // fingerprint unknown → name only
    }

    [Fact]
    public void A_second_copy_never_steals_a_present_files_entry()
    {
        var d = new SongDoc();
        d.Files.Add(new SongFileEntry { Name = "a.vmd", Size = 10, Sha1 = "abc", Tpose = true });
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a.vmd", "a - copy.vmd" };
        Assert.Null(d.Find("a - copy.vmd", 10, "abc", present));
        Assert.Equal("a.vmd", d.Files[0].Name);
    }

    [Fact]
    public void Round_trip_keeps_everything_and_omits_defaults()
    {
        var d = new SongDoc();
        d.Files.Add(new SongFileEntry { Name = "lip/日本語.vmd", Size = 5, Sha1 = "ff", Kind = "facelip" });
        d.Files.Add(new SongFileEntry { Name = "plain.vmd" });
        d.Music.Offset = 0.25; d.Camera.Side = -1.5; d.Camera.Zoom = 2;
        d.Setup = new SongSetup { Dancers = { new SongSetupDancer { Dance = new SongFileRef { Name = "a.vmd" }, Layers = { new SongFileRef { Name = "lip/日本語.vmd" } } } },
                                  Camera = new SongSetupPick { File = new SongFileRef { Name = "cam.vmd" }, On = true } };
        d.Prune();
        var json = d.ToJson();
        Assert.Contains("日本語", json);
        Assert.DoesNotContain("\"tpose\"", json);
        var r = SongDoc.Parse(json);
        Assert.Single(r.Files);
        Assert.Equal("facelip", r.Files[0].Kind);
        Assert.Equal(0.25, r.Music.Offset);
        Assert.Equal(-1.5, r.Camera.Side);
        Assert.Equal("lip/日本語.vmd", r.Setup!.Dancers[0].Layers[0].Name);
        Assert.True(r.Setup.Camera!.On);
        Assert.Null(r.Setup.Music);
    }

    [Fact]
    public void Missing_file_is_a_fresh_doc()
    {
        var d = SongDoc.Load(Json, out var note);
        Assert.Empty(d.Files);
        Assert.Equal("", note);
        Assert.Equal(1.0, d.Camera.Zoom);
    }

    [Fact]
    public void Corrupt_file_is_kept_as_bad_and_never_overwritten()
    {
        File.WriteAllText(Json, "{ not json");
        var d = SongDoc.Load(Json, out var note);
        Assert.Empty(d.Files);
        Assert.Contains("song.json.bad", note);
        Assert.False(File.Exists(Json));
        Assert.Equal("{ not json", File.ReadAllText(Json + ".bad"));

        File.WriteAllText(Json, "[1,2");   // a second corrupt one → .bad2, the first .bad untouched
        SongDoc.Load(Json, out _);
        Assert.Equal("{ not json", File.ReadAllText(Json + ".bad"));
        Assert.Equal("[1,2", File.ReadAllText(Json + ".bad2"));
    }

    [Fact]
    public void Save_replaces_via_temp_file()
    {
        File.WriteAllText(Json, "old");
        var d = new SongDoc();
        d.Music.Offset = -3;
        SongDoc.Save(Json, d.ToJson());
        Assert.False(File.Exists(Json + ".tmp"));
        Assert.Equal(-3, SongDoc.Load(Json, out _).Music.Offset);
    }

    [Fact]
    public void Unknown_fields_and_nulls_are_tolerated()
    {
        var d = SongDoc.Parse("{\"version\":2,\"future\":1,\"files\":null,\"music\":null,\"setup\":{\"dancers\":[null,{\"dance\":null}]}}");
        Assert.Empty(d.Files);
        Assert.Equal(0, d.Music.Offset);
        Assert.Single(d.Setup!.Dancers);
    }
}
