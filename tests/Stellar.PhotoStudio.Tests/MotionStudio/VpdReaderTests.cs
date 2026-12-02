using System;
using System.IO;
using System.Linq;
using System.Text;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

// POSE panel "MMD files": .vpd (MMD pose text) → one-frame VMD for the converter (Vmd/VpdReader.cs).
public sealed class VpdReaderTests
{
    private const string Sample =
        "Vocaloid Pose Data file\r\n\r\n" +
        "miku.osm;\t\t// 親ファイル名\r\n" +
        "3;\t\t\t\t// 総ポーズボーン数\r\n\r\n" +
        "Bone0{センター\r\n  0.000000,1.500000,-0.250000;\t\t// trans x,y,z\r\n  0.000000,0.000000,0.000000,1.000000;\t// Quaternion x,y,z,w\r\n}\r\n\r\n" +
        "Bone1{左腕\r\n  0.000000,0.000000,0.000000;\r\n  0.000000,0.000000,0.382683,0.923880;\r\n}\r\n\r\n" +
        "Bone2{右足ＩＫ\r\n  0.5,0.25,-1;\r\n  0,0,0,1;\r\n}\r\n\r\n" +
        "Morph0{まばたき\r\n  0.500000;\r\n}\r\n";

    private static Encoding Sjis => CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    [Fact]
    public void Shift_jis_file_parses_bones_and_skips_morphs()
    {
        var pose = VpdReader.Parse(Sjis.GetBytes(Sample));
        Assert.Equal("miku.osm", pose.ModelName);
        Assert.Equal(new[] { "センター", "左腕", "右足ＩＫ" }, pose.Bones.Select(b => b.Name));
        Assert.Equal(1.5, pose.Bones[0].Pos.Y, 6);
        Assert.Equal(-0.25, pose.Bones[0].Pos.Z, 6);
        Assert.Equal(0.382683, pose.Bones[1].Rot.Z, 6);
        Assert.Equal(-1.0, pose.Bones[2].Pos.Z, 6);
    }

    [Fact]
    public void Utf8_with_and_without_bom_parses_the_same()
    {
        var plain = VpdReader.Parse(Encoding.UTF8.GetBytes(Sample));
        var bom = VpdReader.Parse(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Sample)).ToArray());
        Assert.Equal(new[] { "センター", "左腕", "右足ＩＫ" }, plain.Bones.Select(b => b.Name));
        Assert.Equal(plain.Bones.Select(b => b.Name), bom.Bones.Select(b => b.Name));
    }

    [Fact]
    public void Not_a_vpd_or_no_bone_throws_invalid_data()
    {
        Assert.Throws<InvalidDataException>(() => VpdReader.Parse(Encoding.ASCII.GetBytes("Vocaloid Motion Data 0002")));
        Assert.Throws<InvalidDataException>(() => VpdReader.Parse(Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() => VpdReader.Parse(Encoding.ASCII.GetBytes("Vocaloid Pose Data file\nm.osm;\n0;\n")));
        Assert.Throws<InvalidDataException>(() =>
            VpdReader.Parse(Encoding.UTF8.GetBytes("Vocaloid Pose Data file\nm.osm;\n1;\nBone0{a\n 1,x,3;\n 0,0,0,1;\n}\n")));
    }

    [Fact]
    public void As_vmd_every_bone_is_one_key_at_frame_zero_with_leg_ik_on()
    {
        var vmd = VpdReader.ToVmd(VpdReader.Parse(Sjis.GetBytes(Sample)));
        var m = VmdReader.Read(vmd);
        Assert.Equal(3, m.Tracks.Count);
        Assert.All(m.Tracks, t => Assert.Equal(new[] { 0 }, t.Frames));
        Assert.Equal(0, m.LastFrame);
        var arm = m.Tracks.Single(t => t.Name == "左腕");
        Assert.Equal(0.382683, arm.Rot[0].Z, 5);
        Assert.Equal(1.5, m.Tracks.Single(t => t.Name == "センター").Pos[0].Y, 5);
        // MMD keeps IK on when it loads a pose: one show/IK record switches the four standard chains ON.
        var ik = Assert.Single(m.IkKeys);
        Assert.Equal(0, ik.Frame);
        Assert.Equal(4, ik.Iks.Count);
        Assert.All(ik.Iks, x => Assert.True(x.On));
        Assert.Contains(ik.Iks, x => MmdNames.NormRaw(x.RawName) == MmdNames.Norm("左つま先ＩＫ"));
        Assert.Empty(m.SectionNotes.Where(n => n.Contains("truncated")));
    }

    [Fact]
    public void Peek_of_the_one_frame_vmd_is_a_one_frame_dance()
    {
        var info = VmdPeek.Scan(new MemoryStream(VpdReader.ToVmd(VpdReader.Parse(Sjis.GetBytes(Sample)))));
        Assert.Equal(VmdKind.Dance, info.Kind);
        Assert.Equal(3, info.BoneKeys);
        Assert.Equal(0, info.BoneLast);
    }
}
