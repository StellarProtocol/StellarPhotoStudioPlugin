using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Stellar.PhotoStudio.Posing;
using Stellar.PhotoStudio.Tests.MotionStudio;
using Xunit;

namespace Stellar.PhotoStudio.Tests.Posing;

// POSE panel "MMD files": the folder listing, what each file holds, the search / ★ view, and frame ↔ Moment (Posing/PoseFiles.cs).
public sealed class PoseFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ps-poses-" + Guid.NewGuid().ToString("N"));

    public PoseFilesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Put(string rel, byte[] bytes)
    {
        var path = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Vpd(string bone = "左腕") =>
        Encoding.UTF8.GetBytes($"Vocaloid Pose Data file\nm.osm;\n1;\nBone0{{{bone}\n 0,0,0;\n 0,0,0,1;\n}}\n");

    [Fact]
    public void Lists_pose_files_root_first_then_each_folder_by_name()
    {
        Put("b.vmd", new VmdBytes().Bone("左腕", 0).Build());
        Put("A.VPD", Vpd());
        Put("readme.txt", new byte[] { 1 });
        Put("Cute/z.vpd", Vpd());
        Put("Cute/Heart hands.vpd", Vpd());
        Put("Action/Jump kick.vmd", new VmdBytes().Bone("左腕", 0).Bone("左腕", 47).Build());
        var files = PoseFiles.List(_root);
        Assert.Equal(new[] { "A.VPD", "b.vmd", "Action/Jump kick.vmd", "Cute/Heart hands.vpd", "Cute/z.vpd" }, files.Select(f => f.Rel));
        Assert.Equal(new[] { "", "", "Action", "Cute", "Cute" }, files.Select(f => f.Group));
        Assert.Equal("Jump kick", files[2].Name);
        Assert.Equal(PoseFileKind.Vpd, files[0].Kind);
        Assert.Equal(PoseFileKind.Vmd, files[1].Kind);
        Assert.All(files, f => Assert.Equal(PoseFile.Unread, f.Frames));   // the listing reads no content
    }

    [Fact]
    public void A_missing_folder_lists_nothing()
    {
        Assert.Empty(PoseFiles.List(Path.Combine(_root, "nope")));
    }

    [Fact]
    public void Peek_counts_body_frames()
    {
        Assert.Equal(1, PoseFiles.PeekFrames(Put("one.vmd", new VmdBytes().Bone("左腕", 0).Bone("右腕", 0).Build()), PoseFileKind.Vmd));
        Assert.Equal(48, PoseFiles.PeekFrames(Put("anim.vmd", new VmdBytes().Bone("左腕", 0).Bone("左腕", 47).Build()), PoseFileKind.Vmd));
        Assert.Equal(1, PoseFiles.PeekFrames(Put("p.vpd", Vpd()), PoseFileKind.Vpd));
    }

    [Fact]
    public void Peek_refuses_files_without_a_body_pose()
    {
        Assert.Equal(PoseFile.Unreadable, PoseFiles.PeekFrames(Put("cam.vmd", new VmdBytes().Camera(0).Camera(30).Build()), PoseFileKind.Vmd));
        Assert.Equal(PoseFile.Unreadable, PoseFiles.PeekFrames(Put("face.vmd", new VmdBytes().Morph("あ", 0, 1f).Build()), PoseFileKind.Vmd));
        Assert.Equal(PoseFile.Unreadable, PoseFiles.PeekFrames(Put("junk.vmd", new byte[] { 1, 2, 3 }), PoseFileKind.Vmd));
        Assert.Equal(PoseFile.Unreadable, PoseFiles.PeekFrames(Put("junk.vpd", Encoding.ASCII.GetBytes("hello")), PoseFileKind.Vpd));
        Assert.Equal(PoseFile.Unreadable, PoseFiles.PeekFrames(Path.Combine(_root, "gone.vpd"), PoseFileKind.Vpd));
    }

    private static PoseFile F(string rel)
    {
        int slash = rel.LastIndexOf('/');
        return new PoseFile { Rel = rel, Group = slash < 0 ? "" : rel[..slash], Name = Path.GetFileNameWithoutExtension(rel), Frames = 1 };
    }

    private static readonly List<PoseFile> Sample = new()
    {
        F("Lean.vpd"), F("Wave.vmd"), F("Action/Jump kick.vmd"), F("Action/Punch.vmd"), F("Cute/Heart hands.vpd"), F("Cute/Peace sign 02.vmd"),
    };

    private static string[] Show(IEnumerable<PoseRow> rows) => rows.Select(r => r.File?.Name ?? "#" + r.Header).ToArray();

    [Fact]
    public void View_has_a_header_per_sub_folder_and_none_for_the_root()
    {
        var rows = PoseFiles.View(Sample, "", _ => false);
        Assert.Equal(new[] { "Lean", "Wave", "#ACTION", "Jump kick", "Punch", "#CUTE", "Heart hands", "Peace sign 02" }, Show(rows));
        Assert.Equal(6, PoseFiles.FileCount(rows));
    }

    [Fact]
    public void Favourites_come_first_inside_their_own_group()
    {
        var favs = new HashSet<string> { "Wave.vmd", "Action/Punch.vmd" };
        var rows = PoseFiles.View(Sample, "", favs.Contains);
        Assert.Equal(new[] { "Wave", "Lean", "#ACTION", "Punch", "Jump kick", "#CUTE", "Heart hands", "Peace sign 02" }, Show(rows));
    }

    [Fact]
    public void Search_matches_name_or_folder_case_insensitively_and_drops_empty_groups()
    {
        Assert.Equal(new[] { "#CUTE", "Peace sign 02" }, Show(PoseFiles.View(Sample, "  PEACE ", _ => false)));
        Assert.Equal(new[] { "#ACTION", "Jump kick", "Punch" }, Show(PoseFiles.View(Sample, "action", _ => false)));
        var none = PoseFiles.View(Sample, "zzz", _ => false);
        Assert.Empty(none);
        Assert.Equal(0, PoseFiles.FileCount(none));
    }

    [Fact]
    public void Frame_and_moment_map_over_the_whole_clip()
    {
        Assert.Equal(0, PoseFrames.FrameOf(0.7f, 1));          // a held pose: always frame 0
        Assert.Equal(0f, PoseFrames.MomentOf(5, 1));
        Assert.Equal(23, PoseFrames.FrameOf(23f / 47f, 48));   // 48 frames = 0..47
        Assert.Equal(47, PoseFrames.FrameOf(1f, 48));
        Assert.Equal(0, PoseFrames.FrameOf(-1f, 48));
        Assert.Equal(1f, PoseFrames.MomentOf(47, 48));
        Assert.Equal(0.5f, PoseFrames.MomentOf(5, 11));
        Assert.Equal(PoseFrames.MomentOf(23, 48), PoseFrames.Snap(0.49f, 48));
    }

    [Fact]
    public void Play_advances_at_30_fps_and_loops()
    {
        Assert.Equal(1f / 47f, PoseFrames.Advance(0f, 1f / 30f, 48), 5);   // one frame
        Assert.Equal(0f, PoseFrames.Advance(0.5f, 1f, 1));
        float wrapped = PoseFrames.Advance(46f / 47f, 2f / 30f, 48);        // two frames past 46 of 47 → 1 frame into the loop
        Assert.Equal(1f / 47f, wrapped, 4);
        Assert.InRange(PoseFrames.Advance(0.9f, 10f, 48), 0f, 1f);
    }

    [Fact]
    public void Conversion_range_never_has_zero_length()
    {
        Assert.Equal((0, 1), PoseFrames.Range(1));
        Assert.Equal((0, 1), PoseFrames.Range(2));
        Assert.Equal((0, 47), PoseFrames.Range(48));
    }
}
