using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class MouthCurveTests
{
    [Theory]
    [InlineData(0f)] [InlineData(0.04f)] [InlineData(0.05f)] [InlineData(0.35f)] [InlineData(0.7f)] [InlineData(1f)]
    public void Hundred_percent_is_the_identity(float w) => Assert.Equal(w, MouthCurve.Open(w, 100), 5);

    [Theory]
    [InlineData(150)] [InlineData(200)] [InlineData(300)]
    public void Closed_stays_closed_and_quiet_values_under_the_gate_are_untouched(int pct)
    {
        Assert.Equal(0f, MouthCurve.Open(0f, pct));
        Assert.Equal(0.04f, MouthCurve.Open(0.04f, pct), 5);
    }

    [Theory]
    [InlineData(100)] [InlineData(130)] [InlineData(200)] [InlineData(250)] [InlineData(300)]
    public void Monotonic_in_the_weight_and_never_above_one(int pct)
    {
        float prev = -1f;
        for (int i = 0; i <= 1000; i++)
        {
            float v = MouthCurve.Open(i / 1000f, pct);
            Assert.True(v >= prev - 1e-6f, $"{pct}% drops at w={i / 1000f}");
            Assert.InRange(v, 0f, 1f);
            prev = v;
        }
    }

    [Fact]
    public void More_percent_never_opens_less()
    {
        for (int i = 0; i <= 100; i++)
        {
            float w = i / 100f, prev = -1f;
            for (int p = 100; p <= 300; p += 10)
            {
                float v = MouthCurve.Open(w, p);
                Assert.True(v >= prev - 1e-6f);
                prev = v;
            }
        }
    }

    [Fact]
    public void Two_hundred_percent_matches_the_offline_fix()
    {
        Assert.Equal(0.45f, MouthCurve.Open(0.05f, 200), 3);   // floor for any sung vowel
        Assert.Equal(1f, MouthCurve.Open(0.70f, 200), 3);      // full open at raw 0.70
        Assert.InRange(MouthCurve.Open(0.35f, 200), 0.68f, 0.76f);   // p50 0.35 → ≈ 0.72
    }
}

public sealed class SongDocMouthTests
{
    [Fact]
    public void Mouth_fields_are_optional_and_round_trip()
    {
        var old = Stellar.PhotoStudio.Songs.SongDoc.Parse("{\"version\":1,\"files\":[{\"name\":\"a.vmd\",\"tpose\":true}]}");
        Assert.Null(old.Files[0].MouthOpen);
        Assert.Null(old.Files[0].MouthShift);
        old.Files[0].MouthOpen = 200; old.Files[0].MouthShift = 4;
        var back = Stellar.PhotoStudio.Songs.SongDoc.Parse(old.ToJson());
        Assert.Equal(1, back.Version);
        Assert.Equal(200, back.Files[0].MouthOpen);
        Assert.Equal(4, back.Files[0].MouthShift);
        var e = new Stellar.PhotoStudio.Songs.SongFileEntry { Name = "b.vmd", MouthShift = -2 };
        Assert.False(e.IsDefault);
    }
}