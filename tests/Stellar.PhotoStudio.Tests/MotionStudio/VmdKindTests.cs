using System.IO;
using System.Security.Cryptography;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class VmdKindTests
{
    [Fact]
    public void Camera_keys_and_no_bones_is_Camera()
    {
        var p = new VmdBytes().Camera(0).Camera(120).Peek();
        Assert.Equal(VmdKind.Camera, p.Kind);
        Assert.Equal(2, p.CameraKeys);
        Assert.Equal(120, p.LastFrame);
    }

    [Fact]
    public void Camera_beats_face_when_there_are_no_bones()
    {
        Assert.Equal(VmdKind.Camera, new VmdBytes().Morph("あ", 3, 1f).Camera(5).Peek().Kind);
    }

    [Fact]
    public void Morph_only_is_FaceLip()
    {
        var p = new VmdBytes().Morph("あ", 0, 0f).Morph("あ", 90, 1f).Peek();
        Assert.Equal(VmdKind.FaceLip, p.Kind);
        Assert.Equal(90, p.LastFrame);
    }

    [Fact]
    public void Head_neck_eye_bones_only_is_FaceLip()
    {
        var p = new VmdBytes().Bone("頭", 0).Bone("首", 10).Bone("両目", 20).Bone("左目", 1).Bone("右目", 1).Morph("い", 5, 1f).Peek();
        Assert.True(p.HeadOnly);
        Assert.Equal(VmdKind.FaceLip, p.Kind);
        Assert.Equal(5, p.DistinctBones);
    }

    [Fact]
    public void Full_width_digit_head_variant_still_counts_as_head()
    {
        Assert.Equal(VmdKind.FaceLip, new VmdBytes().Bone("首１", 0).Bone("頭", 0).Peek().Kind);
    }

    [Fact]
    public void Any_body_bone_makes_it_a_Dance()
    {
        var p = new VmdBytes().Bone("頭", 0).Bone("センター", 0).Bone("左腕", 300).Peek();
        Assert.False(p.HeadOnly);
        Assert.Equal(VmdKind.Dance, p.Kind);
        Assert.Equal(300, p.LastFrame);
    }

    [Fact]
    public void Old_file_without_trailing_sections_is_still_a_Dance()
    {
        Assert.Equal(VmdKind.Dance, new VmdBytes { OmitTrailing = true }.Bone("センター", 4).Peek().Kind);
    }

    [Fact]
    public void Empty_or_garbage_is_Bad_and_never_throws()
    {
        Assert.Equal(VmdKind.Bad, new VmdBytes().Peek().Kind);
        var g = VmdPeek.Scan(new MemoryStream(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.Equal(VmdKind.Bad, g.Kind);
        Assert.NotEqual("", g.Error);
        var trunc = new VmdBytes().Bone("センター", 0).Bone("センター", 9).Build();
        Assert.Equal(VmdKind.Bad, VmdPeek.Scan(new MemoryStream(trunc, 0, trunc.Length - 50)).Kind);
    }

    [Fact]
    public void First_arm_key_is_the_lowest_frame_not_the_first_record()
    {
        var p = new VmdBytes().Bone("左腕", 30, VmdBytes.RotZ(10)).Bone("左腕", 0, VmdBytes.RotZ(45)).Peek();
        Assert.Equal(45.0, TposeRule.ArmAngleDeg(p.ArmL), 3);
    }

    [Fact]
    public void Fingerprint_is_sha1_of_every_byte_and_peek_matches()
    {
        var bytes = new VmdBytes().Bone("センター", 7).Morph("あ", 2, 1f).Build();
        var path = Path.Combine(Path.GetTempPath(), "ps-fp-" + System.Guid.NewGuid().ToString("N") + ".vmd");
        File.WriteAllBytes(path, bytes);
        try
        {
            var (info, sha1) = FileFingerprint.Scan(path, music: false);
            Assert.Equal(VmdKind.Dance, info!.Kind);
            Assert.Equal(System.Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant(), sha1);
            Assert.Equal(sha1, FileFingerprint.Of(bytes));
        }
        finally { File.Delete(path); }
    }
}
