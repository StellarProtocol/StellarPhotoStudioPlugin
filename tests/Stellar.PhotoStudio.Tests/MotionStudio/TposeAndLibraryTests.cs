using System;
using System.IO;
using System.Linq;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class TposeRuleTests
{
    [Theory]
    [InlineData(45.0, false)]
    [InlineData(60.0, false)]
    [InlineData(74.9, false)]
    [InlineData(76.9, true)]
    [InlineData(93.0, true)]
    [InlineData(106.0, true)]
    public void Cutoff_is_75_degrees(double deg, bool hint)
    {
        var p = new VmdBytes().Bone("左腕", 0, VmdBytes.RotZ(deg)).Bone("右腕", 0, VmdBytes.RotZ(-deg)).Peek();
        double mean = TposeRule.MeanArmAngleDeg(p);
        Assert.Equal(deg, mean, 3);
        Assert.Equal(hint, TposeRule.LooksTpose(mean));
    }

    [Fact]
    public void Mean_of_both_arms_and_one_side_alone()
    {
        var p = new VmdBytes().Bone("左腕", 0, VmdBytes.RotZ(80)).Bone("右腕", 0, VmdBytes.RotZ(74)).Peek();
        Assert.Equal(77.0, TposeRule.MeanArmAngleDeg(p), 3);   // Umi-like: 79.9 / 73.9 → hint
        var one = new VmdBytes().Bone("右腕", 0, VmdBytes.RotZ(50)).Peek();
        Assert.Equal(50.0, TposeRule.MeanArmAngleDeg(one), 3);
        Assert.True(double.IsNaN(TposeRule.MeanArmAngleDeg(new VmdBytes().Bone("センター", 0).Peek())));
        Assert.False(TposeRule.LooksTpose(double.NaN));
    }

    [Fact]
    public void Angle_is_the_rotation_angle_whatever_the_axis()
    {
        var q = Q4.AxisAngle(new V3(1, 0, 1), 90 * Math.PI / 180);   // forward + down swing
        Assert.Equal(90.0, TposeRule.ArmAngleDeg(q), 3);
    }
}

public sealed class SongLibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ps-lib-" + Guid.NewGuid().ToString("N"));
    public SongLibraryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Touch(string rel) { var p = Path.Combine(_dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, "x"); }

    [Fact]
    public void Subfolders_are_songs_loose_files_first_nested_files_included()
    {
        Touch("loose.vmd"); Touch("readme.txt"); Touch("x.vmdx");
        Touch("Zeta/b.vmd"); Touch("Alpha/dance.vmd"); Touch("Alpha/lip/face.vmd"); Touch("Alpha/song.MP3"); Touch("Alpha/song.json");
        Directory.CreateDirectory(Path.Combine(_dir, "Empty"));
        var songs = SongLibrary.Scan(_dir);
        Assert.Equal(new[] { "", "Alpha", "Empty", "Zeta" }, songs.Select(s => s.Name).ToArray());
        Assert.True(songs[0].IsLoose);
        Assert.Equal(new[] { "loose.vmd" }, songs[0].Files.Select(f => f.Rel).ToArray());
        Assert.Equal(Path.Combine(_dir, "song.json"), songs[0].SongJsonPath);
        Assert.Equal(new[] { "dance.vmd", "lip/face.vmd", "song.MP3" }, songs[1].Files.Select(f => f.Rel).ToArray());
        Assert.True(songs[1].Files[2].IsMusic);
        Assert.Equal("face", songs[1].Files[1].Name);
        Assert.Empty(songs[2].Files);
    }

    [Fact]
    public void No_loose_song_without_loose_files_and_missing_folder_is_empty()
    {
        Touch("Song/a.vmd");
        Assert.Single(SongLibrary.Scan(_dir));
        Assert.Empty(SongLibrary.Scan(Path.Combine(_dir, "nope")));
    }
}
