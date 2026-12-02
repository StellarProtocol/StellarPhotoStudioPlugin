using System.Collections.Generic;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class SongPlannerTests
{
    private static PlanFile F(string name, VmdKind k, long size = 1, string sha = "") => new(name + ".vmd", name, size, sha, k);

    [Fact]
    public void Dances_in_file_order_and_one_face_goes_to_everyone()
    {
        var files = new List<PlanFile>
        {
            F("cam", VmdKind.Camera), F("C motion", VmdKind.Dance), F("L motion", VmdKind.Dance), F("lip", VmdKind.FaceLip),
            F("R motion", VmdKind.Dance), new("song.wav", "song", 1, "", VmdKind.Music),
        };
        var p = SongPlanner.Auto(files, 21);
        Assert.Equal(new[] { 1, 2, 4 }, new[] { p.Dancers[0].Dance, p.Dancers[1].Dance, p.Dancers[2].Dance });
        Assert.All(p.Dancers, d => Assert.Equal(new[] { 3 }, d.Layers));
        Assert.Equal(0, p.Camera);
        Assert.Equal(5, p.Music);
        Assert.True(p.CameraOn && p.MusicOn);
        Assert.Equal(3, p.DancersWithLayer);
        Assert.Empty(p.UnusedFaces);
    }

    [Fact]
    public void Several_faces_go_one_to_one_by_best_name_match_leftovers_unused()
    {
        var files = new List<PlanFile>
        {
            F("[Motion] Snow Halation - 01 Honoka", VmdKind.Dance), F("[Motion] Snow Halation - 02 Eli", VmdKind.Dance),
            F("[Lip] Snow Halation - 02 Eli", VmdKind.FaceLip), F("[Lip] Snow Halation - 01 Honoka", VmdKind.FaceLip),
            F("[Lip] Snow Halation - 03 Kotori", VmdKind.FaceLip),
        };
        var p = SongPlanner.Auto(files, 21);
        Assert.Equal(new[] { 3 }, p.Dancers[0].Layers);
        Assert.Equal(new[] { 2 }, p.Dancers[1].Layers);
        Assert.Equal(new[] { 4 }, p.UnusedFaces);
        Assert.Equal(3, p.FaceFiles);
    }

    [Fact]
    public void No_camera_or_music_means_switched_off_and_extra_dances_dropped()
    {
        var files = new List<PlanFile> { F("a", VmdKind.Dance), F("b", VmdKind.Dance), F("c", VmdKind.Dance) };
        var p = SongPlanner.Auto(files, 2);
        Assert.Equal(2, p.Dancers.Count);
        Assert.Equal(1, p.DancesDropped);
        Assert.Equal(-1, p.Camera);
        Assert.False(p.CameraOn || p.MusicOn);
    }

    [Fact]
    public void Saved_setup_resolves_by_name_then_fingerprint_and_reports_missing()
    {
        var files = new List<PlanFile> { F("renamed dance", VmdKind.Dance, 50, "abc"), F("lip", VmdKind.FaceLip), F("cam", VmdKind.Camera) };
        var setup = new SongSetup
        {
            Dancers =
            {
                new SongSetupDancer { Dance = new SongFileRef { Name = "old dance.vmd", Size = 50, Sha1 = "ABC" }, Layers = { new SongFileRef { Name = "LIP.vmd" } } },
                new SongSetupDancer { Dance = new SongFileRef { Name = "gone.vmd", Size = 9, Sha1 = "zz" } },
                new SongSetupDancer(),
            },
            Camera = new SongSetupPick { File = new SongFileRef { Name = "cam.vmd" }, On = false },
            Music = new SongSetupPick { File = new SongFileRef { Name = "song.wav" }, On = true },
        };
        var p = SongPlanner.FromSetup(setup, files, 21);
        Assert.True(p.FromSetup);
        Assert.Equal(3, p.Dancers.Count);
        Assert.Equal(0, p.Dancers[0].Dance);
        Assert.Equal(new[] { 1 }, p.Dancers[0].Layers);
        Assert.Equal(-1, p.Dancers[1].Dance);
        Assert.Equal(-1, p.Dancers[2].Dance);
        Assert.Equal(2, p.Camera);
        Assert.False(p.CameraOn);
        Assert.Equal(-1, p.Music);
        Assert.False(p.MusicOn);
        Assert.Equal(new[] { "gone.vmd", "song.wav" }, p.Missing);
    }

    [Fact]
    public void Match_score_is_longest_common_substring_ignoring_case()
    {
        Assert.Equal(5, SongPlanner.MatchScore("ABCDE-x", "zabcde"));
        Assert.Equal(0, SongPlanner.MatchScore("abc", "xyz"));
        Assert.Equal(0, SongPlanner.MatchScore("", "xyz"));
    }
}
